#nullable enable
// T-W3.8-03 [Edit] tests —
// local:T-W3.8-03:external-upm-lifecycle-67 — the external UPM
// extension lifecycle end to end through the real `unity` CLI on the
// exact editor version, extending AT-F01 with the visibility rows
// this ticket adds: immutable full-SHA install, manifest/lock byte
// evidence, trust/discovery/atomic registration, describe/search/
// validate/execute/observe, failure diagnostics, removal, and
// same-SHA REINSTALL visibility — each leg recorded as a structured
// evidence row, never a bare exit code.
//
// The pinned sample SHA is preserved verbatim from the AT-F01 suite;
// trust, integrity and provenance checks are asserted, never weakened.
// Fixture discipline follows CliSmokeAtf01Tests: manifest and lock
// are captured byte-exact and restored, every install/removal reload
// is crossed at the sanctioned WaitForDomainReload boundary, and
// reload-crossing state rides SessionState.
using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using static OpWeave.Pipeline.Tests.CliTransport;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// <c>local:T-W3.8-03:external-upm-lifecycle-67</c> — install →
    /// trust/discovery → execute → remove → same-SHA reinstall →
    /// remove, all through the spawned <c>unity</c> CLI.
    /// </summary>
    internal sealed class ExternalUpmLifecycleTests
    {
        // SessionState slot carrying the evidence artifact path across
        // each install/removal crossing — the reload rebuilds locals.
        private const string UpmEvidencePathKey =
            "OpWeave.UpmLifecycle.EvidencePath";

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var probe = s_scriptReloadRequested;
            if (probe is null ||
                !probe.IsStatic ||
                probe.GetParameters().Length != 0 ||
                probe.ReturnType != typeof(bool))
            {
                Assert.Fail(
                    "the domain-reload pending probe is unavailable " +
                    "on Unity " + Application.unityVersion + ": " +
                    ScriptReloadProbeType + "." +
                    ScriptReloadProbeMethod +
                    " in the UnityEditor assembly must be a static, " +
                    "parameterless method returning bool");
            }
        }

        [UnitySetUp]
        public IEnumerator UnitySetUp()
        {
            LogAssert.ignoreFailingMessages = true;
            // Same recovery discipline as the AT-F01 fixture: a dead
            // predecessor may have left the sample installed with the
            // originals backed up — restore first so the capture is
            // the project's own baseline.
            RestoreOriginalSync();
            CaptureOriginal();
            if (SessionState.GetString(TreeDigestKey, "").Length == 0)
            {
                SessionState.SetString(
                    TreeDigestKey, OpWeaveTreeDigest());
            }
            yield return WaitAgentServiceReady();
        }

        [UnityTearDown]
        public IEnumerator UnityTearDown()
        {
            // Whatever stage the test died at, the project's own
            // manifest/lock bytes go back before the digest verdict —
            // a leftover sample install is removed first so the
            // restore does not fight a pending operation.
            if (PackageInstalled(SamplePackage))
            {
                UnityEditor.PackageManager.Client.Remove(
                    SamplePackage);
                yield return WaitUntil(
                    () => !PackageInstalled(SamplePackage));
            }
            RestoreOriginalSync();
            AssetDatabase.Refresh();

            // The removal or the restore may have armed a reload — and
            // one reload can queue another — so drain every pending
            // crossing here at this enumerator's top level (UTF
            // rejects WaitForDomainReload from a nested coroutine),
            // re-arming the deadline after each crossing since locals
            // do not survive it.
            var drainDeadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (ReloadPending() &&
                   EditorApplication.timeSinceStartup < drainDeadline)
            {
                if (ScriptReloadRequested())
                {
                    ArmBoundary("teardown-drain");
                    s_domainAlive = true;
                    yield return new WaitForDomainReload();
                    AssertBoundaryOwned("teardown-drain");
                    Assert.That(s_domainAlive, Is.False,
                        "a teardown reload was never crossed");
                    s_domainAlive = false;
                    drainDeadline =
                        EditorApplication.timeSinceStartup +
                        WaitTimeoutSec;
                }
                yield return null;
            }
            Assert.That(ProjectMatchesOriginal(), Is.True,
                "the project was not restored to its captured " +
                "manifest/lock state after the lifecycle test");
            Assert.That(SampleFullyRemoved(), Is.True,
                "the sample's Editor assembly stayed loaded after " +
                "the restore — the removal reload was never crossed");

            RestoreOriginalSync();
            DeleteBackupDir();
            LogAssert.ignoreFailingMessages = false;
            Assert.That(
                OpWeaveTreeDigest(),
                Is.EqualTo(
                    SessionState.GetString(TreeDigestKey, "")),
                "Packages/com.opweave.workflow changed on disk " +
                "during the UPM lifecycle test");
        }

        // The pre-reload half of one install/removal leg: spawn the
        // CLI call, assert the JSON receipt, and prove the reload it
        // armed is pending. The crossing itself must sit in the test
        // method — UTF restores only the top-level enumerator's PC
        // after a domain reload, so a WaitForDomainReload inside this
        // nested coroutine would skip whatever follows it here AND
        // leave every local rebuilt; the caller owns the boundary and
        // re-loads its evidence collector afterwards.
        private IEnumerator CliPackageVerb(
            string verb, CliEvidence evidence, string stage)
        {
            var call = new CliResult();
            yield return RunCli(
                call, 300000,
                new[] { "package", verb }
                    .Concat(
                        verb == "add"
                            ? new[] { "--identifier", SampleDependency }
                            : new[] { "--name", SamplePackage })
                    .Concat(new[] { "--confirm" })
                    .ToArray());
            var callJson = CliJson(call, "package " + verb);
            AssertCliSucceeded(call, callJson, "package " + verb);
            evidence.AddCli(
                stage, "unity command package " + verb +
                    (verb == "add"
                        ? " --identifier <repo#SHA>"
                        : " --name " + SamplePackage) + " --confirm",
                call, null, "pass");

            AssetDatabase.Refresh();
            yield return QuietSettle();
            yield return WaitForReloadPending();
            Assert.That(ReloadPending(), Is.True,
                ReloadTimeoutMessage("the sample " + verb));
        }

        private static void AssertLockEntry(
            CliEvidence evidence, string stage)
        {
            var entry = LockEntry();
            Assert.That(entry, Is.Not.Null,
                "packages-lock.json must carry " + SamplePackage);
            var dependencies = entry!["dependencies"] as JObject;
            var hash = (string?)entry["hash"];
            Assert.That(hash, Is.EqualTo(SamplePinnedSha),
                "the lockfile must pin the exact full SHA — got " +
                (hash ?? "<none>"));
            Assert.That((string?)entry["source"], Is.EqualTo("git"),
                "the lockfile entry must record a git source");
            evidence.Add(
                stage, "lockfile evidence", "pass",
                "source=git, hash=" + hash +
                ", dependencies=" +
                (dependencies?.Count.ToString() ?? "0"));
        }

        private IEnumerator AssertDiscoveryAndTrust(
            CliEvidence evidence, string stage)
        {
            // The Registry snapshot: the custom Operation registered
            // atomically, and the health surfaces report cleanly.
            var status = new CliResult();
            yield return RunCliReadOnly(
                status, CliCallTimeoutMs,
                "opweave", "get_registry_status");
            var statusJson = CliJson(status, "get_registry_status");
            AssertCliSucceeded(
                status, statusJson, "get_registry_status");
            var statusData = AgentData(statusJson);
            Assert.That(
                statusData["stale"]?.Value<bool>(), Is.False,
                "the post-" + stage + " snapshot must not be stale");
            var counts = statusData["counts"] as JObject;
            Assert.That(
                counts?["custom"]?.Value<int>() ?? 0,
                Is.GreaterThanOrEqualTo(1),
                "the registry must count the custom Operation");
            Assert.That(statusData["failures"], Is.Not.Null,
                "the status must carry the candidate-failures " +
                "surface");
            Assert.That(statusData["exclusions"], Is.Not.Null,
                "the status must carry the exclusions surface");
            Assert.That(
                statusData["settingsDiagnostics"], Is.Not.Null,
                "the status must carry the settings-diagnostics " +
                "surface");
            evidence.AddCli(
                stage, "unity command opweave get_registry_status",
                status, AgentEnvelope(statusJson), "pass",
                note: "counts=" +
                    counts?.ToString(
                        Newtonsoft.Json.Formatting.None));

            // Discovery: the origin:custom search names the sample.
            var search = new CliResult();
            yield return RunCliReadOnly(
                search, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--origin", "custom");
            var searchJson = CliJson(search, "search_operations");
            AssertCliSucceeded(
                search, searchJson, "search_operations --origin custom");
            var items = AgentData(searchJson)["items"] as JArray;
            Assert.That(
                items is not null &&
                items.Any(
                    i => (string?)i["id"] == SampleOperationId),
                Is.True,
                "Agent search must find the sample Operation");
            evidence.AddCli(
                stage,
                "unity command opweave search_operations " +
                    "--origin custom",
                search, AgentEnvelope(searchJson), "pass");

            // Trust/provenance: describe carries the custom origin,
            // the package identity and integrity fingerprints.
            var describe = new CliResult();
            yield return RunCliReadOnly(
                describe, CliCallTimeoutMs,
                "opweave", "describe_operation",
                "--id", SampleOperationId);
            var describeJson =
                CliJson(describe, "describe_operation sample");
            AssertCliSucceeded(
                describe, describeJson, "describe_operation");
            var described = AgentData(describeJson);
            Assert.That(
                (string?)described["origin"], Is.EqualTo("custom"),
                "the sample Operation must register as " +
                "origin:custom");
            Assert.That(
                (string?)described["packageId"],
                Is.EqualTo(SamplePackage),
                "describe must name the declaring package");
            Assert.That(
                (string?)described["assemblyName"],
                Is.EqualTo(SampleEditorAssembly),
                "describe must name the defining assembly");
            var fingerprints =
                described["fingerprints"] as JObject;
            Assert.That(
                (string?)fingerprints?["descriptorHash"],
                Is.Not.Null.And.Not.Empty,
                "the descriptor integrity hash must be present");
            Assert.That(
                (string?)fingerprints?["implementationHash"],
                Is.Not.Null.And.Not.Empty,
                "the compiled implementation hash must be present");
            evidence.AddCli(
                stage,
                "unity command opweave describe_operation " +
                    "--id " + SampleOperationId,
                describe, AgentEnvelope(describeJson), "pass",
                note: "origin=custom, packageId=" + SamplePackage +
                    ", descriptorHash+implementationHash present");
        }

        private IEnumerator AssertSampleAbsent(
            CliEvidence evidence, string stage)
        {
            Assert.That(LockEntry(), Is.Null,
                "packages-lock.json must drop the " + SamplePackage +
                " entry");
            evidence.Add(
                stage, "lockfile evidence", "pass",
                "no " + SamplePackage + " entry");

            // The removed TypeProvider makes the producesType filter
            // unresolvable — OW-TYPE-001 is the removal evidence.
            var typed = new CliResult();
            yield return RunCliReadOnly(
                typed, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", SampleTypeId);
            var typedJson =
                CliJson(typed, "search_operations removed type");
            var typedEnvelope = AgentEnvelope(typedJson);
            Assert.That(
                typedEnvelope["ok"]?.Value<bool>(), Is.False,
                "a producesType search for the removed Type must " +
                "fail, not return items");
            Assert.That(
                ((typedEnvelope["errors"] as JArray) ?? new JArray())
                    .Any(e => (string?)e["code"] == "OW-TYPE-001"),
                Is.True,
                "the removed Type must surface OW-TYPE-001 — got: " +
                DescribeEnvelopeErrors(typedEnvelope));
            evidence.AddCli(
                stage,
                "unity command opweave search_operations " +
                    "--producesType <removed>",
                typed, typedEnvelope, "pass");

            var custom = new CliResult();
            yield return RunCliReadOnly(
                custom, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--origin", "custom");
            var customJson = CliJson(custom, "search custom absent");
            AssertCliSucceeded(
                custom, customJson,
                "search_operations --origin custom");
            var items = AgentData(customJson)["items"] as JArray;
            Assert.That(
                items is null ||
                !items.Any(
                    i => (string?)i["id"] == SampleOperationId),
                Is.True,
                "the removed Operation must not survive in search");
            evidence.AddCli(
                stage,
                "unity command opweave search_operations " +
                    "--origin custom",
                custom, AgentEnvelope(customJson), "pass");
        }

        // The full lifecycle: install at the pinned SHA → trust and
        // discovery → validate/execute/observe → refusal diagnostics →
        // remove with absence proofs → same-SHA reinstall with
        // restored visibility → final removal.
        [UnityTest]
        [Timeout(1800000)]
        public IEnumerator ExternalUpm_LifecycleWithSameShaReinstall_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();
            yield return WaitAgentServiceReady();

            // ── pre-install manifest/lock byte evidence.
            var manifestBefore = ReadBytesOrNull(ManifestPath);
            var lockBefore = ReadBytesOrNull(LockPath);
            Assert.That(manifestBefore, Is.Not.Null.And.Not.Empty,
                "manifest.json must exist before the lifecycle");
            evidence.Add(
                "pre-install", "manifest/lock bytes", "pass",
                "manifest " + Sha256Hex(manifestBefore!)
                    .Substring(0, 12) +
                ", lock " +
                (lockBefore is null
                    ? "absent"
                    : Sha256Hex(lockBefore).Substring(0, 12)));
            Assert.That(PackageInstalled(SamplePackage), Is.False,
                "the sample must not be installed before the test");
            Assert.That(SampleFullyRemoved(), Is.True,
                "no stale sample registration may pre-exist");

            // ── install at the immutable full SHA.
            yield return CliPackageVerb(
                "add", evidence, "install");
            // crossing — top level only (see CliPackageVerb): the
            // evidence file and SessionState carry what the rebuilt
            // locals cannot.
            SessionState.SetString(
                UpmEvidencePathKey,
                evidence.Persist("upm-lifecycle"));
            ArmBoundary("install");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("install");
            Assert.That(s_domainAlive, Is.False,
                "the sample install did not cross a domain reload");
            // The install's import/compile chain is not atomic — one
            // package change can queue a further reload wave that
            // stays armed through the sanctioned crossing (the same
            // wave the teardown drains). UTF stores a resumable PC
            // only at this top level, so a crossing inside the nested
            // coroutines below rebuilds every local null and corrupts
            // UTF's resume bookkeeping — the harness NRE signature —
            // which is why every pending crossing is drained here
            // before the nested legs continue. The pass loop re-arms
            // the budget after an unsanctioned crossing: a wave that
            // fires inside the plain yield ends the inner wait on the
            // dead deadline, and the pass restarts it so queued waves
            // still drain instead of surviving into the nested legs.
            for (var drainPass = 0; drainPass < 4; drainPass++)
            {
                var drainDeadline =
                    EditorApplication.timeSinceStartup + WaitTimeoutSec;
                while ((ReloadPending() ||
                        EditorApplication.isUpdating) &&
                       EditorApplication.timeSinceStartup < drainDeadline)
                {
                    if (ScriptReloadRequested())
                    {
                        ArmBoundary("install-drain");
                        s_domainAlive = true;
                        yield return new WaitForDomainReload();
                        AssertBoundaryOwned("install-drain");
                        Assert.That(s_domainAlive, Is.False,
                            "a post-install reload wave was never " +
                            "crossed");
                        s_domainAlive = false;
                        drainDeadline =
                            EditorApplication.timeSinceStartup +
                            WaitTimeoutSec;
                    }
                    yield return null;
                }
                if (!ReloadPending() && !EditorApplication.isUpdating)
                {
                    break;
                }
            }
            evidence = CliEvidence.Load(
                SessionState.GetString(UpmEvidencePathKey, ""));
            yield return WaitAgentServiceReady();
            Assert.That(PackageInstalled(SamplePackage), Is.True,
                "the sample did not install");
            AssertLockEntry(evidence, "install");
            var manifestAfter = File.ReadAllText(ManifestPath);
            Assert.That(
                manifestAfter.Contains(SamplePackage) &&
                manifestAfter.Contains(SamplePinnedSha),
                Is.True,
                "manifest.json must record the pinned dependency " +
                "(package id + full SHA): " + manifestAfter);
            evidence.Add(
                "install", "manifest evidence", "pass",
                "dependency " + SamplePackage + "#" +
                SamplePinnedSha.Substring(0, 12) + "… recorded");

            // ── trust/discovery/atomic registration.
            yield return AssertDiscoveryAndTrust(evidence, "install");

            // ── describe/search/validate/execute/observe on the
            // sample's own shipped workflow.
            var workflow = SampleWorkflowBody();
            var validate = new CliResult();
            yield return RunCliReadOnly(
                validate, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", workflow);
            var validateJson = CliJson(validate, "validate_workflow");
            var validateEnvelope = AgentEnvelope(validateJson);
            Assert.That(
                validateEnvelope["ok"]?.Value<bool>(), Is.True,
                "sample validate_workflow: " +
                DescribeEnvelopeErrors(validateEnvelope));
            var planHash =
                (string?)AgentData(validateJson)["planHash"];
            Assert.That(planHash, Is.Not.Null.And.Not.Empty);
            evidence.AddCli(
                "install", "unity command opweave validate_workflow " +
                    "--workflow <sample>",
                validate, validateEnvelope, "pass");

            var execute = new CliResult();
            yield return RunCli(
                execute, CliCallTimeoutMs,
                "opweave", "execute_workflow",
                "--workflow", workflow,
                "--expectedPlanHash", planHash!);
            // The exact reply goes to an artifact file before any
            // extraction runs: a later extraction failure must still
            // carry the wire bytes as evidence — the w3803 NRE path
            // discarded them entirely.
            PersistCliArtifact(execute, "execute_workflow");
            var executeJson = CliJson(execute, "execute_workflow");
            var executeEnvelope = AgentEnvelope(executeJson);
            Assert.That(
                executeEnvelope["ok"]?.Value<bool>(), Is.True,
                "sample execute_workflow: " +
                DescribeEnvelopeErrors(executeEnvelope));
            var runId = (string?)AgentData(executeJson)["runId"];
            Assert.That(runId, Is.Not.Null.And.Not.Empty);
            evidence.AddCli(
                "install", "unity command opweave execute_workflow " +
                    "--workflow <sample>",
                execute, executeEnvelope, "pass", runId: runId);

            var runBox = new RunStateBox();
            yield return PollRunToDecided(runBox, runId!);
            Assert.That(runBox.State, Is.EqualTo("succeeded"),
                "the sample workflow must succeed — final state " +
                runBox.State);

            var logs = new CliResult();
            yield return RunCliReadOnly(
                logs, CliCallTimeoutMs,
                "opweave", "get_run_logs",
                "--runId", runId!);
            var logsJson = CliJson(logs, "get_run_logs");
            AssertCliSucceeded(logs, logsJson, "get_run_logs");
            evidence.AddCli(
                "observe", "unity command opweave get_run_logs " +
                    "--runId <sample-run>",
                logs, AgentEnvelope(logsJson), "pass", runId: runId);

            var runs = new CliResult();
            yield return RunCliReadOnly(
                runs, CliCallTimeoutMs,
                "opweave", "list_runs",
                "--limit", "10");
            var runsJson = CliJson(runs, "list_runs");
            AssertCliSucceeded(runs, runsJson, "list_runs");
            // runId must never be lambda-captured in this method: a
            // captured local is hoisted into a display-class object
            // created once at method entry, and UTF's post-reload
            // resume rebuilds the iterator with that field null — the
            // first closure store after the sanctioned install
            // crossing throws a bare NRE (the w3803 failure reported
            // at the execute leg's runId assignment). A plain scan
            // keeps runId a state-machine field, assigned fresh in
            // the post-resume flow.
            var runListed = false;
            foreach (var runEntry in
                     (AgentData(runsJson)["runs"] as JArray) ??
                     new JArray())
            {
                if ((string?)runEntry["runId"] == runId)
                {
                    runListed = true;
                    break;
                }
            }
            Assert.That(
                runListed, Is.True,
                "list_runs must name the sample Run");
            evidence.AddCli(
                "observe", "unity command opweave list_runs " +
                    "--limit 10",
                runs, AgentEnvelope(runsJson), "pass", runId: runId);

            // ── failure diagnostics: a workflow referencing a bogus
            // Operation refuses OW-OP-001 while the sample is
            // installed — the failure surface is exercised on a live
            // registry, not only after removal.
            var bogus =
                "{\"schemaVersion\":\"1.0\"," +
                "\"id\":\"example.upm-lifecycle-bogus\"," +
                "\"nodes\":[" +
                "{\"id\":\"start\",\"operation\":\"core.start\"," +
                "\"version\":1}," +
                "{\"id\":\"bogus\",\"operation\":\"no.such.operation\"," +
                "\"version\":1}]," +
                "\"controlEdges\":[" +
                "{\"from\":\"start\",\"fromPort\":\"next\"," +
                "\"to\":\"bogus\"}]}";
            var refused = new CliResult();
            yield return RunCliReadOnly(
                refused, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", bogus);
            var refusedJson = CliJson(refused, "validate bogus");
            var refusedEnvelope = AgentEnvelope(refusedJson);
            Assert.That(
                refusedEnvelope["ok"]?.Value<bool>(), Is.False,
                "the bogus-Operation workflow must refuse");
            Assert.That(
                ((refusedEnvelope["errors"] as JArray) ?? new JArray())
                    .Any(e => (string?)e["code"] == "OW-OP-001"),
                Is.True,
                "the refusal must be OW-OP-001 — got: " +
                DescribeEnvelopeErrors(refusedEnvelope));
            evidence.AddCli(
                "diagnostics",
                "validate_workflow --workflow <bogus-op>",
                refused, refusedEnvelope, "pass");

            // ── removal: the §X.9 acceptance — nothing survives.
            yield return CliPackageVerb(
                "remove", evidence, "removal");
            // crossing — top level only (see CliPackageVerb): the
            // evidence file and SessionState carry what the rebuilt
            // locals cannot.
            SessionState.SetString(
                UpmEvidencePathKey,
                evidence.Persist("upm-lifecycle"));
            ArmBoundary("removal");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("removal");
            Assert.That(s_domainAlive, Is.False,
                "the sample removal did not cross a domain reload");
            // Same drain as the install leg: a pending wave that
            // survives the sanctioned crossing would fire inside a
            // nested coroutine below, rebuilding every local null on
            // UTF's stale resume position.
            for (var drainPass = 0; drainPass < 4; drainPass++)
            {
                var drainDeadline =
                    EditorApplication.timeSinceStartup + WaitTimeoutSec;
                while ((ReloadPending() ||
                        EditorApplication.isUpdating) &&
                       EditorApplication.timeSinceStartup < drainDeadline)
                {
                    if (ScriptReloadRequested())
                    {
                        ArmBoundary("removal-drain");
                        s_domainAlive = true;
                        yield return new WaitForDomainReload();
                        AssertBoundaryOwned("removal-drain");
                        Assert.That(s_domainAlive, Is.False,
                            "a post-removal reload wave was never " +
                            "crossed");
                        s_domainAlive = false;
                        drainDeadline =
                            EditorApplication.timeSinceStartup +
                            WaitTimeoutSec;
                    }
                    yield return null;
                }
                if (!ReloadPending() && !EditorApplication.isUpdating)
                {
                    break;
                }
            }
            evidence = CliEvidence.Load(
                SessionState.GetString(UpmEvidencePathKey, ""));
            yield return WaitAgentServiceReady();
            Assert.That(PackageInstalled(SamplePackage), Is.False,
                "the sample stayed registered after removal");
            yield return AssertSampleAbsent(evidence, "removal");

            var statusAfterRemove = new CliResult();
            yield return RunCliReadOnly(
                statusAfterRemove, CliCallTimeoutMs,
                "opweave", "get_registry_status");
            var removeDiff =
                (AgentData(CliJson(
                    statusAfterRemove, "get_registry_status"))
                    ["diff"])?.ToString(
                        Newtonsoft.Json.Formatting.None) ?? "";
            Assert.That(
                removeDiff.Contains(SampleOperationId) &&
                removeDiff.Contains("\"removed\""),
                Is.True,
                "the registry diff must report the Operation as " +
                "removed: " + removeDiff);
            evidence.AddCli(
                "removal",
                "unity command opweave get_registry_status (diff)",
                statusAfterRemove,
                AgentEnvelope(CliJson(
                    statusAfterRemove, "get_registry_status")),
                "pass", note: "diff reports removed");

            // ── same-SHA reinstall: visibility must return with the
            // immutable identity intact.
            yield return CliPackageVerb(
                "add", evidence, "reinstall");
            // crossing — top level only (see CliPackageVerb): the
            // evidence file and SessionState carry what the rebuilt
            // locals cannot.
            SessionState.SetString(
                UpmEvidencePathKey,
                evidence.Persist("upm-lifecycle"));
            ArmBoundary("reinstall");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("reinstall");
            Assert.That(s_domainAlive, Is.False,
                "the same-SHA reinstall did not cross a domain reload");
            // Same drain as the install leg: a pending wave that
            // survives the sanctioned crossing would fire inside a
            // nested coroutine below, rebuilding every local null on
            // UTF's stale resume position.
            for (var drainPass = 0; drainPass < 4; drainPass++)
            {
                var drainDeadline =
                    EditorApplication.timeSinceStartup + WaitTimeoutSec;
                while ((ReloadPending() ||
                        EditorApplication.isUpdating) &&
                       EditorApplication.timeSinceStartup < drainDeadline)
                {
                    if (ScriptReloadRequested())
                    {
                        ArmBoundary("reinstall-drain");
                        s_domainAlive = true;
                        yield return new WaitForDomainReload();
                        AssertBoundaryOwned("reinstall-drain");
                        Assert.That(s_domainAlive, Is.False,
                            "a post-reinstall reload wave was never " +
                            "crossed");
                        s_domainAlive = false;
                        drainDeadline =
                            EditorApplication.timeSinceStartup +
                            WaitTimeoutSec;
                    }
                    yield return null;
                }
                if (!ReloadPending() && !EditorApplication.isUpdating)
                {
                    break;
                }
            }
            evidence = CliEvidence.Load(
                SessionState.GetString(UpmEvidencePathKey, ""));
            yield return WaitAgentServiceReady();
            Assert.That(PackageInstalled(SamplePackage), Is.True,
                "the same-SHA reinstall did not land");
            AssertLockEntry(evidence, "reinstall");
            yield return AssertDiscoveryAndTrust(evidence, "reinstall");

            var statusAfterReinstall = new CliResult();
            yield return RunCliReadOnly(
                statusAfterReinstall, CliCallTimeoutMs,
                "opweave", "get_registry_status");
            var addedDiff =
                (AgentData(CliJson(
                    statusAfterReinstall, "get_registry_status"))
                    ["diff"])?.ToString(
                        Newtonsoft.Json.Formatting.None) ?? "";
            Assert.That(
                addedDiff.Contains(SampleOperationId) &&
                addedDiff.Contains("\"added\""),
                Is.True,
                "the registry diff must report the reinstalled " +
                "Operation as added: " + addedDiff);
            evidence.AddCli(
                "reinstall",
                "unity command opweave get_registry_status (diff)",
                statusAfterReinstall,
                AgentEnvelope(CliJson(
                    statusAfterReinstall, "get_registry_status")),
                "pass", note: "diff reports added at the same SHA");

            // Re-validate the sample workflow post-reinstall — the
            // document rides SessionState across the reloads.
            var revalidate = new CliResult();
            yield return RunCliReadOnly(
                revalidate, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", SampleWorkflowBody());
            var revalidateEnvelope =
                AgentEnvelope(CliJson(revalidate, "revalidate"));
            Assert.That(
                revalidateEnvelope["ok"]?.Value<bool>(), Is.True,
                "the reinstalled sample must validate again — " +
                DescribeEnvelopeErrors(revalidateEnvelope));
            evidence.AddCli(
                "reinstall",
                "unity command opweave validate_workflow " +
                    "--workflow <sample>",
                revalidate, revalidateEnvelope, "pass");

            // ── final removal; the teardown's restore puts the
            // manifest/lock bytes back regardless.
            yield return CliPackageVerb(
                "remove", evidence, "final-removal");
            // crossing — top level only (see CliPackageVerb): the
            // evidence file and SessionState carry what the rebuilt
            // locals cannot.
            SessionState.SetString(
                UpmEvidencePathKey,
                evidence.Persist("upm-lifecycle"));
            ArmBoundary("final-removal");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("final-removal");
            Assert.That(s_domainAlive, Is.False,
                "the final removal did not cross a domain reload");
            // Same drain as the install leg: a pending wave that
            // survives the sanctioned crossing would fire inside a
            // nested coroutine below, rebuilding every local null on
            // UTF's stale resume position.
            for (var drainPass = 0; drainPass < 4; drainPass++)
            {
                var drainDeadline =
                    EditorApplication.timeSinceStartup + WaitTimeoutSec;
                while ((ReloadPending() ||
                        EditorApplication.isUpdating) &&
                       EditorApplication.timeSinceStartup < drainDeadline)
                {
                    if (ScriptReloadRequested())
                    {
                        ArmBoundary("final-removal-drain");
                        s_domainAlive = true;
                        yield return new WaitForDomainReload();
                        AssertBoundaryOwned("final-removal-drain");
                        Assert.That(s_domainAlive, Is.False,
                            "a post-final-removal reload wave was " +
                            "never crossed");
                        s_domainAlive = false;
                        drainDeadline =
                            EditorApplication.timeSinceStartup +
                            WaitTimeoutSec;
                    }
                    yield return null;
                }
                if (!ReloadPending() && !EditorApplication.isUpdating)
                {
                    break;
                }
            }
            evidence = CliEvidence.Load(
                SessionState.GetString(UpmEvidencePathKey, ""));
            yield return WaitAgentServiceReady();
            yield return AssertSampleAbsent(evidence, "final-removal");
            evidence.Persist("upm-lifecycle");
        }
    }
}
