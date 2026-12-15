#nullable enable
// T-W3.8-02 [Edit] tests — local:T-W3.8-02:cli-smoke-atf01 — the G-06
// release gate's CLI half (SPEC §T.1 G-06, §T.2 AT-F01, §G0): on the
// pinned com.unity.pipeline 0.9.1-exp.1, drive the real `unity` CLI
// (a separate product, owner-installed) against THIS running Editor's
// pipeline server — command listing, a minimal search/validate/execute
// smoke, and the §T.2 AT-F01 external-extension flow end to end:
// install the independent OpWeave-Sample-Operations Git package at an
// immutable full commit SHA through `unity command package add`,
// atomic registration, Agent search finds it, validate, execute,
// remove leaves no Registry entry, and no file under
// Packages/com.opweave.workflow/ changes.
//
// Fixture shape follows T-W2.13-02's SampleExtensionInstallRemoveTests:
// the project's manifest and lockfile are captured byte-exact and
// restored, every install/removal reload is crossed at the sanctioned
// `yield return new WaitForDomainReload()` boundary, and state that
// must cross a reload rides SessionState or the backup files. Unlike
// that suite nothing here calls the in-process AgentApi — every Agent
// assertion travels through a spawned `unity` process over the real
// `unity command opweave <name>` surface, exactly the transport a
// caller outside the Editor uses.
//
// CLI facts (L-01, docs.unity3d.com com.unity.pipeline@0.9): the
// server auto-starts in batchmode, publishes
// Library/Pipeline/.unity-pipeline-port, keeps port and evalToken
// across a domain reload, and the CLI exits EDITOR_NOT_RUNNING during
// the ~0.6 s outage — a retry after the crossing always answers. The
// `package` group ships add/remove/list/resolve/search/status;
// mutating calls take a bare `--confirm` flag (boolean grammar). The
// CLI's own `--query`/`--limit`/`--tags` listing options collide with
// same-named command arguments, so searches here bind through
// producesType / prefix / origin, never the colliding names.
//
// This file lives in OpWeave.Pipeline.Tests, which compiles only
// while com.unity.pipeline 0.9.1-exp.1 is installed — the §G0 support
// pin itself: an unverified version compiles out both adapter and
// suite instead of ever presenting itself as supported.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.TestTools;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using static OpWeave.Pipeline.Tests.CliTransport;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// <c>local:T-W3.8-02:cli-smoke-atf01</c> — pinned-version CLI smoke
    /// and the AT-F01 external-extension flow driven through the real
    /// <c>unity command</c> CLI.
    /// </summary>
    internal sealed class CliSmokeAtf01Tests
    {
        // ---------- suite setup / teardown ----------

        // The pending-reload proof every domain crossing below arms on
        // is only as strong as the probe it polls: if this Unity
        // version does not carry it, the fixture fails here — before
        // any package change — instead of silently degrading to an
        // isCompiling-only check that re-opens the missed-request
        // race the probe exists to close.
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
                    "the domain-reload pending probe is unavailable on " +
                    "Unity " + Application.unityVersion + ": " +
                    ScriptReloadProbeType + "." + ScriptReloadProbeMethod +
                    " in the UnityEditor assembly must be a static, " +
                    "parameterless method returning bool");
            }
        }

        [UnitySetUp]
        public IEnumerator UnitySetUp()
        {
            LogAssert.ignoreFailingMessages = true;

            // A run that died before its teardown may have left the
            // sample installed with the originals still backed up —
            // restore from the backup first so the capture records the
            // project's own baseline, never the sample's leftovers.
            RestoreOriginalSync();
            CaptureOriginal();

            if (SessionState.GetString(TreeDigestKey, "").Length == 0)
            {
                SessionState.SetString(
                    TreeDigestKey, OpWeaveTreeDigest());
            }

            var deadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while ((!ProjectMatchesOriginal() || !SampleFullyRemoved()) &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
            if (!ProjectMatchesOriginal() || !SampleFullyRemoved())
            {
                RestoreOriginalSync();
                AssetDatabase.Refresh();
                yield return WaitForReloadPending();
                Assert.That(ReloadPending(), Is.True,
                    ReloadTimeoutMessage("the manifest/lock restore"));
                yield return new WaitForDomainReload();
            }
            // A reload the restore left queued still fires on the next
            // reload-lock release — drain it from this method's own
            // enumerator (a nested enumerator may not yield
            // WaitForDomainReload) so the test body starts on a settled
            // domain and the reload it crosses is provably the
            // install's own compile.
            // `deadline` died with every other local at the crossing
            // above — the drain runs on a fresh budget armed on this
            // domain, re-armed after each further crossing inside the
            // loop so queued reloads all drain instead of the loop
            // silently ending on a zeroed field.
            var drainDeadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (ReloadPending() &&
                   EditorApplication.timeSinceStartup < drainDeadline)
            {
                if (ScriptReloadRequested())
                {
                    yield return new WaitForDomainReload();
                    drainDeadline =
                        EditorApplication.timeSinceStartup +
                        WaitTimeoutSec;
                }
                yield return null;
            }
            Assert.That(ProjectMatchesOriginal(), Is.True,
                "the project did not settle on its captured " +
                "manifest/lock state");
            Assert.That(SampleFullyRemoved(), Is.True,
                "the sample's Editor assembly stayed loaded — a " +
                "previous teardown never crossed the removal reload");

            // Borrowing the project's manifest is non-destructive only
            // while the project does not already depend on the sample:
            // installing then removing a real dependency would rewrite
            // state the fixture may only restore. A declared dependency
            // is an unmet environment precondition, never a silent pass.
            var manifestText = File.ReadAllText(ManifestPath);
            if (manifestText.Contains(SamplePackage))
            {
                Assert.Inconclusive(
                    "precondition unmet: the project already depends " +
                    "on " + SamplePackage);
            }
        }

        [UnityTearDown]
        public IEnumerator UnityTearDown()
        {
            LogAssert.ignoreFailingMessages = true;
            RestoreOriginalSync();

            var deadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (!ProjectMatchesOriginal() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
            if (!ProjectMatchesOriginal() || !SampleFullyRemoved())
            {
                RestoreOriginalSync();
                AssetDatabase.Refresh();
                yield return WaitForReloadPending();
                Assert.That(ReloadPending(), Is.True,
                    ReloadTimeoutMessage("the manifest/lock restore"));
                yield return new WaitForDomainReload();
            }
            // A reload the removal or the restore left queued still
            // fires on the next reload-lock release — cross each one
            // here so the next test's setup meets a settled domain.
            // The WaitForDomainReload sits in this method's own
            // enumerator: the Unity Test Framework rejects it from a
            // nested enumerator.
            // `deadline` died with every other local at the crossing
            // above — the drain runs on a fresh budget armed on this
            // domain, re-armed after each further crossing inside the
            // loop so queued reloads all drain instead of the loop
            // silently ending on a zeroed field.
            var drainDeadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (ReloadPending() &&
                   EditorApplication.timeSinceStartup < drainDeadline)
            {
                if (ScriptReloadRequested())
                {
                    yield return new WaitForDomainReload();
                    drainDeadline =
                        EditorApplication.timeSinceStartup +
                        WaitTimeoutSec;
                }
                yield return null;
            }
            Assert.That(ProjectMatchesOriginal(), Is.True,
                "the project was not restored to its captured " +
                "manifest/lock state after the CLI probe");
            Assert.That(SampleFullyRemoved(), Is.True,
                "the sample's Editor assembly stayed loaded after " +
                "the restore — the removal reload was never crossed");

            // §T.2 pass condition: no file under
            // Packages/com.opweave.workflow/ changed — the tree digest
            // captured at session start must still hold.
            var baseline = SessionState.GetString(TreeDigestKey, "");
            Assert.That(baseline, Is.Not.Empty,
                "no com.opweave.workflow tree digest was captured");
            Assert.That(OpWeaveTreeDigest(), Is.EqualTo(baseline),
                "a file under Packages/com.opweave.workflow/ changed " +
                "during the CLI smoke/AT-F01 tests");

            DeleteBackupDir();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            SessionState.EraseString(TreeDigestKey);
            SessionState.EraseString(SampleWorkflowKey);
        }

        // ---------- §G0 / §T.1 G-06 pinned version ----------

        // The support pin, checked without launching a process: the
        // project manifest declares exactly com.unity.pipeline
        // 0.9.1-exp.1, the installed package reports that version, the
        // adapter assembly is compiled — and both gated asmdefs compile
        // ONLY under that exact version (versionDefines), so a
        // different Pipeline version can never present itself as
        // supported: the adapter and its command surface simply do not
        // exist (SPEC §G0, the "unverified is not supported" rule the
        // ticket's errors-and-boundaries criterion records).
        [Test]
        public void PinnedPipelineVersion_IsDeclaredAndGated()
        {
            var manifest = File.ReadAllText(ManifestPath);
            Assert.That(
                manifest.Contains(
                    "\"" + PipelinePackage + "\": \"" +
                    PipelinePinnedVersion + "\""),
                Is.True,
                "the project manifest must pin " + PipelinePackage +
                " to " + PipelinePinnedVersion);

            var info = PackageInfo.FindForPackageName(PipelinePackage);
            Assert.That(info, Is.Not.Null,
                PipelinePackage + " is not installed — the gated " +
                "test assembly cannot be running");
            Assert.That(info!.version, Is.EqualTo(PipelinePinnedVersion),
                "the installed Pipeline version must be the pinned " +
                PipelinePinnedVersion);

            var adapter = FindAssembly("OpWeave.Pipeline");
            Assert.That(adapter, Is.Not.Null,
                "the OpWeave.Pipeline adapter assembly is not compiled");

            // The compile gate itself is the "not reported as
            // supported" mechanism: both asmdefs must gate on exactly
            // the pinned version.
            var packageRoot = Path.GetFullPath(
                PackageInfo.FindForPackageName(OpWeavePackage)!
                    .resolvedPath);
            foreach (var relative in new[]
            {
                Path.Combine(
                    "Editor", "Pipeline", "OpWeave.Pipeline.asmdef"),
                Path.Combine(
                    "Tests", "Editor", "Pipeline",
                    "OpWeave.Pipeline.Tests.asmdef"),
            })
            {
                var asmdef = File.ReadAllText(
                    Path.Combine(packageRoot, relative));
                Assert.That(
                    asmdef.Contains(
                        "\"expression\": \"" + PipelinePinnedVersion + "\""),
                    Is.True,
                    relative + " must versionDefines-gate on exactly " +
                    PipelinePinnedVersion);
            }
        }


        // ---------- §T.1 G-06: command listing + minimal smoke ----------

        // `unity command opweave` on the pinned version lists exactly the
        // 14 §H1 commands, and a minimal search → validate → execute →
        // status/logs round trip works through the same real CLI surface
        // (the release gate's second half; the Git-UPM half is
        // local:T-W3.8-01).
        [UnityTest]
        [Timeout(600000)]
        public IEnumerator CommandListing_AndMinimalFlow_ViaUnityCli()
        {
            LogAssert.ignoreFailingMessages = true;
            _ = FindUnityCli();

            var descriptorDeadline =
                EditorApplication.timeSinceStartup + CliReadyDeadlineSec;
            while (!ServerDescriptorPresent() &&
                   EditorApplication.timeSinceStartup < descriptorDeadline)
            {
                yield return null;
            }
            Assert.That(ServerDescriptorPresent(), Is.True,
                "the pipeline server never published its descriptor at " +
                DescriptorPath);
            yield return WaitAgentServiceReady();

            // ── command listing: the group's own listing must name all
            // 14 SPEC §H1 commands.
            var listing = new CliResult();
            yield return RunCliReadOnly(
                listing, CliCallTimeoutMs, "opweave");
            var listingJson = CliJson(listing, "opweave group listing");
            AssertCliSucceeded(
                listing, listingJson, "opweave group listing");
            foreach (var name in s_expectedCommands)
            {
                Assert.That(
                    listing.Stdout.Contains("opweave " + name) ||
                    listing.Stdout.Contains("opweave." + name) ||
                    listing.Stdout.Contains("\"" + name + "\""),
                    Is.True,
                    "the CLI listing does not name opweave " + name +
                    " — " + listing.Describe());
            }

            // ── minimal search: a catalog query over the CLI returns
            // the standard Operation.
            var search = new CliResult();
            yield return RunCliReadOnly(
                search, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", "unity.GameObjectRef");
            AssertCliSucceeded(
                search, CliJson(search, "search_operations"),
                "search_operations");
            var searchData = AgentData(CliJson(search, "search_operations"));
            var items = searchData["items"] as JArray;
            Assert.That(items, Is.Not.Null.And.Not.Empty,
                "search_operations must return items");
            Assert.That(
                items!.Any(
                    i => (string?)i["id"] == "unity.gameobject.find"),
                Is.True,
                "the search must find unity.gameobject.find: " +
                (items?.ToString(Newtonsoft.Json.Formatting.None) ??
                    "<none>"));

            // ── describe the same Operation over the CLI.
            var describe = new CliResult();
            yield return RunCliReadOnly(
                describe, CliCallTimeoutMs,
                "opweave", "describe_operation",
                "--id", "unity.gameobject.find");
            var describeJson = CliJson(describe, "describe_operation");
            AssertCliSucceeded(describe, describeJson, "describe_operation");
            var described = AgentData(describeJson);
            Assert.That((string?)described["id"],
                Is.EqualTo("unity.gameobject.find"));

            // ── minimal validate + execute: start →
            // unity.gameobject.find over a GameObject this test creates
            // — read-only, idempotent, leaves no project change.
            var probeName = "OpWeaveCliSmoke" + Guid.NewGuid().ToString("N");
            var probe = new GameObject(probeName);
            try
            {
                var workflow =
                    "{\"schemaVersion\":\"1.0\",\"id\":\"example.cli-smoke-find\"," +
                    "\"nodes\":[" +
                    "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
                    "{\"id\":\"find\",\"operation\":\"unity.gameobject.find\",\"version\":1," +
                    "\"parameters\":{\"name\":\"" + probeName + "\"}}]," +
                    "\"controlEdges\":[" +
                    "{\"from\":\"start\",\"fromPort\":\"next\",\"to\":\"find\"}]}";

                var validate = new CliResult();
                yield return RunCliReadOnly(
                    validate, CliCallTimeoutMs,
                    "opweave", "validate_workflow",
                    "--workflow", workflow);
                var validateJson = CliJson(validate, "validate_workflow");
                AssertCliSucceeded(
                    validate, validateJson, "validate_workflow");
                var validateEnvelope = AgentEnvelope(validateJson);
                Assert.That(
                    validateEnvelope["ok"]?.Value<bool>(), Is.True,
                    "validate_workflow: " +
                    DescribeEnvelopeErrors(validateEnvelope));
                var planHash =
                    (string?)AgentData(validateJson)["planHash"];
                Assert.That(planHash, Is.Not.Null.And.Not.Empty,
                    "validate_workflow must report the §D0.1 planHash");

                var execute = new CliResult();
                yield return RunCli(
                    execute, CliCallTimeoutMs,
                    "opweave", "execute_workflow",
                    "--workflow", workflow,
                    "--expectedPlanHash", planHash!);
                var executeJson = CliJson(execute, "execute_workflow");
                AssertCliSucceeded(
                    execute, executeJson, "execute_workflow");
                var executeEnvelope = AgentEnvelope(executeJson);
                Assert.That(
                    executeEnvelope["ok"]?.Value<bool>(), Is.True,
                    "execute_workflow: " +
                    DescribeEnvelopeErrors(executeEnvelope));
                var runId =
                    (string?)AgentData(executeJson)["runId"];
                Assert.That(runId, Is.Not.Null.And.Not.Empty,
                    "a successful execute_workflow names the Run");

                var runBox = new RunStateBox();
                yield return PollRunToDecided(runBox, runId!);
                Assert.That(runBox.State, Is.EqualTo("succeeded"),
                    "the minimal find workflow must succeed — final " +
                    "state " + runBox.State);

                var logs = new CliResult();
                yield return RunCliReadOnly(
                    logs, CliCallTimeoutMs,
                    "opweave", "get_run_logs",
                    "--runId", runId!);
                var logsJson = CliJson(logs, "get_run_logs");
                AssertCliSucceeded(logs, logsJson, "get_run_logs");
                var changes =
                    AgentData(logsJson)["changes"] as JArray;
                Assert.That(changes, Is.Not.Null.And.Empty,
                    "the read-only find Run journals no change");
            }
            finally
            {
                if (probe is not null)
                {
                    UnityEngine.Object.DestroyImmediate(probe);
                }
            }
        }


        // ---------- §T.2 AT-F01 through the CLI ----------

        // The full external-extension flow on the real `unity` CLI:
        // `package add` installs the independent sample Git UPM at the
        // immutable full SHA, the domain-startup Registry build
        // registers Operation + TypeProvider + Codec atomically
        // (§X.4 / §C3), Agent search finds the Operation, validate and
        // execute succeed, `package remove` leaves no Registry entry —
        // and nothing under Packages/com.opweave.workflow/ changes
        // (§T.2, verified by the teardown tree digest).
        [UnityTest]
        [Timeout(1200000)]
        public IEnumerator Atf01_InstallSearchValidateExecuteRemove_ViaUnityCli()
        {
            LogAssert.ignoreFailingMessages = true;
            _ = FindUnityCli();

            yield return WaitAgentServiceReady();

            // ── install through the CLI: the pipeline package group's
            // `package add` at the immutable full-SHA Git URL — never a
            // local clone, file: substitute or moving tag. Async: the
            // answer is the in_progress receipt; the reload it arms is
            // crossed below at the sanctioned boundary.
            var add = new CliResult();
            yield return RunCli(
                add, 300000,
                "package", "add",
                "--identifier", SampleDependency,
                "--confirm");
            var addJson = CliJson(add, "package add");
            AssertCliSucceeded(add, addJson, "package add");

            yield return WaitUntil(() => PackageInstalled(SamplePackage));
            Assert.That(PackageInstalled(SamplePackage), Is.True,
                "the sample package never registered with UPM after " +
                "`unity command package add`");

            AssetDatabase.Refresh();
            yield return QuietSettle();
            yield return WaitForReloadPending();
            Assert.That(ReloadPending(), Is.True,
                ReloadTimeoutMessage("the sample install"));
            ArmBoundary("install");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("install");
            Assert.That(s_domainAlive, Is.False,
                "the sample install did not cross a domain reload");

            // ── post-reload: the server is back on the same port and
            // token (L-01); the Agent service installs again.
            yield return WaitAgentServiceReady();

            // §X.4 attestation: the lock records the resolved commit —
            // exactly the pinned full SHA — and the provenance the
            // Agent surface reports agrees.
            var lockEntry = LockEntry();
            Assert.That(lockEntry, Is.Not.Null,
                "packages-lock.json must carry a " + SamplePackage +
                " entry after the install");
            Assert.That(
                (string?)lockEntry!["source"], Is.EqualTo("git"),
                "the lockfile entry must record a git dependency");
            Assert.That(
                (string?)lockEntry["hash"], Is.EqualTo(SamplePinnedSha),
                "the resolved commit must be the pinned SHA");

            // atomic registration: ONE published build admitted the
            // Operation, its TypeProvider and the BonePose type — the
            // §C3 rule-8 snapshot the Agent catalog reads.
            var search = new CliResult();
            yield return RunCliReadOnly(
                search, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", SampleTypeId);
            var searchJson = CliJson(search, "search_operations");
            AssertCliSucceeded(search, searchJson, "search_operations");
            var items = AgentData(searchJson)["items"] as JArray;
            Assert.That(
                items is not null &&
                items.Any(i => (string?)i["id"] == SampleOperationId),
                Is.True,
                "Agent search must find " + SampleOperationId +
                " — " + (items?.ToString(
                    Newtonsoft.Json.Formatting.None) ?? "<no items>"));

            var describe = new CliResult();
            yield return RunCliReadOnly(
                describe, CliCallTimeoutMs,
                "opweave", "describe_operation",
                "--id", SampleOperationId);
            var describeJson = CliJson(describe, "describe_operation");
            AssertCliSucceeded(
                describe, describeJson, "describe_operation");
            var described = AgentData(describeJson);
            Assert.That((string?)described["id"],
                Is.EqualTo(SampleOperationId));
            Assert.That((string?)described["origin"],
                Is.EqualTo("custom"));
            Assert.That((string?)described["packageId"],
                Is.EqualTo(SamplePackage),
                "the Registry's own provenance must name the " +
                "defining package");
            Assert.That((string?)described["resolvedCommit"],
                Is.EqualTo(SamplePinnedSha),
                "the Registry's own provenance must attest the " +
                "resolved commit " + SamplePinnedSha);

            var types = new CliResult();
            yield return RunCliReadOnly(
                types, CliCallTimeoutMs,
                "opweave", "list_types",
                "--prefix", "org.opweave.sample");
            var typesJson = CliJson(types, "list_types");
            AssertCliSucceeded(types, typesJson, "list_types");
            var typeEntries = AgentData(typesJson)["types"] as JArray;
            Assert.That(
                typeEntries is not null &&
                typeEntries.Any(
                    t => (string?)t["id"] == SampleTypeId ||
                         (string?)t["typeId"] == SampleTypeId ||
                         t.ToString().Contains(SampleTypeId)),
                Is.True,
                "the sample's custom Type " + SampleTypeId +
                " must be registered in the same atomic build");

            // The persisted diff records the registration — the same
            // atomic pass the snapshot published.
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
                "the published snapshot must not be stale");
            var diffText =
                statusData["diff"]?.ToString(
                    Newtonsoft.Json.Formatting.None) ?? "";
            Assert.That(
                diffText.Contains(SampleOperationId) &&
                diffText.Contains("\"added\""),
                Is.True,
                "the registry diff must record the sample Operation " +
                "as added: " + diffText);

            // ── validate + execute the shipped sample workflow through
            // the CLI.
            var workflow = SampleWorkflowBody();

            var validate = new CliResult();
            yield return RunCliReadOnly(
                validate, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", workflow);
            var validateJson = CliJson(validate, "validate_workflow");
            AssertCliSucceeded(
                validate, validateJson, "validate_workflow");
            var validateEnvelope = AgentEnvelope(validateJson);
            Assert.That(
                validateEnvelope["ok"]?.Value<bool>(), Is.True,
                "sample validate_workflow: " +
                DescribeEnvelopeErrors(validateEnvelope));
            var planHash =
                (string?)AgentData(validateJson)["planHash"];
            Assert.That(planHash, Is.Not.Null.And.Not.Empty,
                "validate_workflow must report the §D0.1 planHash");

            var execute = new CliResult();
            yield return RunCli(
                execute, CliCallTimeoutMs,
                "opweave", "execute_workflow",
                "--workflow", workflow,
                "--expectedPlanHash", planHash!);
            var executeJson = CliJson(execute, "execute_workflow");
            AssertCliSucceeded(
                execute, executeJson, "execute_workflow");
            var executeEnvelope = AgentEnvelope(executeJson);
            Assert.That(
                executeEnvelope["ok"]?.Value<bool>(), Is.True,
                "sample execute_workflow: " +
                DescribeEnvelopeErrors(executeEnvelope));
            var runId = (string?)AgentData(executeJson)["runId"];
            Assert.That(runId, Is.Not.Null.And.Not.Empty,
                "a successful execute_workflow names the Run");

            var runBox = new RunStateBox();
            yield return PollRunToDecided(runBox, runId!);
            Assert.That(runBox.State, Is.EqualTo("succeeded"),
                "the sample workflow must succeed — final state " +
                runBox.State);

            // The documented result: exactly the 'pose' output, a
            // BonePose at (0, 1, 0), read back as plain JSON — the
            // Codec contract the package itself documents.
            var finalStatus = new CliResult();
            yield return RunCliReadOnly(
                finalStatus, CliCallTimeoutMs,
                "opweave", "get_run_status",
                "--runId", runId!);
            var outputs =
                AgentData(CliJson(finalStatus, "get_run_status"))
                    ["outputs"] as JObject;
            var pose = outputs?["pose"] as JObject;
            Assert.That(pose, Is.Not.Null,
                "the Run's 'pose' output must be a BonePose object: " +
                (outputs?.ToString(
                    Newtonsoft.Json.Formatting.None) ?? "<none>"));
            Assert.That((double?)pose!["x"], Is.EqualTo(0.0));
            Assert.That((double?)pose["y"], Is.EqualTo(1.0));
            Assert.That((double?)pose["z"], Is.EqualTo(0.0));

            var logs = new CliResult();
            yield return RunCliReadOnly(
                logs, CliCallTimeoutMs,
                "opweave", "get_run_logs",
                "--runId", runId!);
            var changes =
                AgentData(CliJson(logs, "get_run_logs"))["changes"]
                    as JArray;
            Assert.That(changes, Is.Not.Null.And.Empty,
                "the sample Run records no project-state change");

            // ── removal through the CLI — the §X.9 acceptance: after
            // the real removal and its reload the Operation,
            // TypeProvider and Codec are gone and no stale Registry
            // entry survives.
            var remove = new CliResult();
            yield return RunCli(
                remove, 300000,
                "package", "remove",
                "--name", SamplePackage,
                "--confirm");
            var removeJson = CliJson(remove, "package remove");
            AssertCliSucceeded(remove, removeJson, "package remove");

            yield return WaitUntil(() => !PackageInstalled(SamplePackage));
            Assert.That(PackageInstalled(SamplePackage), Is.False,
                "the sample package stayed registered after " +
                "`unity command package remove`");

            AssetDatabase.Refresh();
            yield return QuietSettle();
            yield return WaitForReloadPending();
            Assert.That(ReloadPending(), Is.True,
                ReloadTimeoutMessage("the sample removal"));
            ArmBoundary("remove");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("remove");
            Assert.That(s_domainAlive, Is.False,
                "the sample removal did not cross a domain reload");

            yield return WaitAgentServiceReady();

            Assert.That(LockEntry(), Is.Null,
                "packages-lock.json must drop the " + SamplePackage +
                " entry after removal");

            // Two removal proofs whose criteria stay valid for an
            // unregistered Type. First, the producesType search itself:
            // the sample's TypeProvider is gone, so the filter Type ID
            // can no longer resolve — OW-TYPE-001 'Unknown type' is
            // the TypeProvider-removal evidence, not a failure of the
            // check (SearchOperations resolve-fails the request
            // through ResolveFilterType → TypeRegistry.Resolve).
            var searchAfter = new CliResult();
            yield return RunCliReadOnly(
                searchAfter, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", SampleTypeId);
            var searchAfterJson =
                CliJson(searchAfter, "search_operations");
            Assert.That(searchAfter.TimedOut, Is.False,
                "search_operations after removal timed out — " +
                searchAfter.Describe());
            var searchAfterEnvelope = AgentEnvelope(searchAfterJson);
            Assert.That(
                searchAfterEnvelope["ok"]?.Value<bool>(), Is.False,
                "a producesType search for the removed package's " +
                "Type must fail once the TypeProvider is gone, not " +
                "return items: " +
                searchAfterJson.ToString(
                    Newtonsoft.Json.Formatting.None));
            Assert.That(
                ((searchAfterEnvelope["errors"] as JArray) ??
                    new JArray())
                    .Any(e => (string?)e["code"] == "OW-TYPE-001"),
                Is.True,
                "the unregistered Type must surface as OW-TYPE-001 " +
                "(unknown Type) — got: " +
                DescribeEnvelopeErrors(searchAfterEnvelope));

            // Second, an origin-filtered listing — a criterion that
            // never resolve-fails — shows no surviving Registry entry
            // for the Operation.
            var customAfter = new CliResult();
            yield return RunCliReadOnly(
                customAfter, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--origin", "custom");
            var customAfterJson = CliJson(
                customAfter, "search_operations --origin custom");
            AssertCliSucceeded(
                customAfter, customAfterJson,
                "search_operations --origin custom");
            var afterItems =
                AgentData(customAfterJson)["items"] as JArray;
            Assert.That(
                afterItems is null ||
                !afterItems.Any(
                    i => (string?)i["id"] == SampleOperationId),
                Is.True,
                "the removed sample Operation must not survive in " +
                "Agent search");

            // A workflow still referencing the removed Operation fails
            // validation with OW-OP-001 — through the public CLI path.
            // The body is re-derived, never trusted across the removal
            // reload: the crossing dropped every pre-reload local (the
            // state machine's fields are rebuilt, not restored), so the
            // post-removal domain reads the same document from the
            // SessionState cache SampleWorkflowBody() fills — the
            // package's own copy is already gone.
            workflow = SampleWorkflowBody();
            var rejected = new CliResult();
            yield return RunCliReadOnly(
                rejected, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", workflow);
            var rejectedJson = CliJson(rejected, "validate_workflow");
            var rejectedEnvelope = AgentEnvelope(rejectedJson);
            Assert.That(
                rejectedEnvelope["ok"]?.Value<bool>(), Is.False,
                "a workflow referencing the removed Operation must " +
                "fail validation");
            Assert.That(
                ((rejectedEnvelope["errors"] as JArray) ?? new JArray())
                    .Any(e => (string?)e["code"] == "OW-OP-001"),
                Is.True,
                "the rejection must be OW-OP-001 (unknown Operation), " +
                "got: " + DescribeEnvelopeErrors(rejectedEnvelope));

            var statusAfter = new CliResult();
            yield return RunCliReadOnly(
                statusAfter, CliCallTimeoutMs,
                "opweave", "get_registry_status");
            var statusAfterJson =
                CliJson(statusAfter, "get_registry_status");
            AssertCliSucceeded(
                statusAfter, statusAfterJson, "get_registry_status");
            var afterDiffText =
                (AgentData(statusAfterJson)["diff"])?.ToString(
                    Newtonsoft.Json.Formatting.None) ?? "";
            Assert.That(
                afterDiffText.Contains(SampleOperationId) &&
                afterDiffText.Contains("\"removed\""),
                Is.True,
                "the registry diff must report the sample Operation " +
                "as removed: " + afterDiffText);
        }
    }
}
