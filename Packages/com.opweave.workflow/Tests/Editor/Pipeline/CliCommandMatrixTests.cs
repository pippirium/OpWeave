#nullable enable
// T-W3.8-03 [Edit] tests — local:T-W3.8-03:pipeline-command-matrix-67 —
// all fourteen pinned SPEC §H1 commands exercised through the real
// external `unity command opweave <name>` transport on the exact
// editor version, never the in-process AgentApi: structured success
// AND failure envelopes, provenance/result completeness and the exact
// command names/argument shapes. A bare process exit code is never
// accepted as success — every command row parses the {ok:...} agent
// envelope (direct or lifted through the §H2 item 5 Pipeline error
// channel) and asserts on its typed payload.
//
// Rows beyond the fourteen commands: the group listing/query (whose
// reply shape carries no agent envelope) and loopback descriptor
// identity (port + non-secret token fingerprint, proving continuity
// across a domain reload), the off-main command trio answering while
// synchronous imports hold the main thread, and domain-reload recovery
// including a cancel-accepted leg on a Run the §E2 start gate keeps
// queued behind an in-flight compile and a mutating sentinel Run.
//
// Every row is recorded through CliTransport.CliEvidence into
// Library/OpWeaveCliMatrixEvidence/ — the artifact the verification
// matrix cites. The evalToken is fingerprinted (SHA-256 prefix), never
// persisted.
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using static OpWeave.Pipeline.Tests.CliTransport;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// <c>local:T-W3.8-03:pipeline-command-matrix-67</c> — the full
    /// fourteen-command matrix, transport descriptor/query, threading
    /// and reload-recovery rows through the spawned <c>unity</c> CLI.
    /// </summary>
    internal sealed class CliCommandMatrixTests
    {
        // A reload-forcing script the suite writes under the claimed
        // probe folder; always deleted (and its reload crossed) by the
        // teardown, so a failed run cannot leave it compiling in.
        private const string ProbeAssetRelPath =
            "Assets/Editor/OpWeaveProbes/CliMatrixReloadProbe.cs";

        // SessionState slots that carry the values the reload test
        // needs after its crossing — locals do not survive it.
        private const string RunIdKey =
            "OpWeave.CliMatrix.RunId";
        private const string SentinelRunIdKey =
            "OpWeave.CliMatrix.SentinelRunId";
        private const string IdentityKey =
            "OpWeave.CliMatrix.DescriptorIdentity";
        private const string EvidencePathKey =
            "OpWeave.CliMatrix.EvidencePath";
        private static string ProbeAssetAbsPath =>
            Path.Combine(
                ProjectRoot,
                ProbeAssetRelPath.Replace(
                    '/', Path.DirectorySeparatorChar));

        // The well-formed-but-unknown runId shape (run_ + 26 chars) —
        // accepted by argument validation so the refusal is the typed
        // OW-RUN-010, not OW-API-001.
        private const string UnknownRunId =
            "run_00000000000000000000000000";

        // A read-only workflow document: start → unity.gameobject.find
        // over a GameObject the test itself creates. Idempotent, leaves
        // no project change — the same body shape the sibling smoke
        // suite drives.
        private static string FindWorkflow(string probeName) =>
            "{\"schemaVersion\":\"1.0\"," +
            "\"id\":\"example.cli-matrix-find\"," +
            "\"nodes\":[" +
            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
            "{\"id\":\"find\",\"operation\":\"unity.gameobject.find\"," +
            "\"version\":1," +
            "\"parameters\":{\"name\":\"" + probeName + "\"}}]," +
            "\"controlEdges\":[" +
            "{\"from\":\"start\",\"fromPort\":\"next\",\"to\":\"find\"}]}";

        // A mutating workflow: start → unity.gameobject.create. Used by
        // the cancel-acceptance leg as the Run the §E2 start gate keeps
        // queued so the cancel lands on a non-terminal state.
        private static string CreateWorkflow(string goName) =>
            "{\"schemaVersion\":\"1.0\"," +
            "\"id\":\"example.cli-matrix-create\"," +
            "\"nodes\":[" +
            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
            "{\"id\":\"create\",\"operation\":\"unity.gameobject.create\"," +
            "\"version\":1," +
            "\"parameters\":{\"name\":\"" + goName + "\"}}]," +
            "\"controlEdges\":[" +
            "{\"from\":\"start\",\"fromPort\":\"next\",\"to\":\"create\"}]}";

        // The gate-holding sentinel workflow: start →
        // unity.script.compile. Admitted while the probe-file compile
        // holds the §E2 item 4 start gate closed it stays Queued; if it
        // started first it suspends on the in-flight compile (SPEC §E3
        // item 4 — a compile OpWeave did not start suspends the active
        // Run under the current conservative §1.4 reading) or waits on
        // its own requested compile — in every shape it is the OLDEST
        // queued mutating Run, so a younger Run queued behind it can
        // never reach Running first.
        private static string CompileSentinelWorkflow() =>
            "{\"schemaVersion\":\"1.0\"," +
            "\"id\":\"example.cli-matrix-sentinel-compile\"," +
            "\"nodes\":[" +
            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
            "{\"id\":\"compile\",\"operation\":\"unity.script.compile\"," +
            "\"version\":1}]," +
            "\"controlEdges\":[" +
            "{\"from\":\"start\",\"fromPort\":\"next\",\"to\":\"compile\"}]}";

        private static string[] EnvelopeErrorCodes(JObject envelope) =>
            ((envelope["errors"] as JArray) ?? new JArray())
                .Select(e => (string?)e!["code"] ?? "?")
                .ToArray();

        private static void AssertEnvelopeFailed(
            JObject envelope, string expectedCode, string what)
        {
            Assert.That(
                envelope["ok"]?.Value<bool>(), Is.False,
                what + " must fail with a structured refusal, got ok:" +
                (envelope["ok"]?.ToString() ?? "missing") + " — " +
                envelope.ToString(Newtonsoft.Json.Formatting.None));
            Assert.That(
                EnvelopeErrorCodes(envelope).Contains(expectedCode),
                Is.True,
                what + " must refuse with " + expectedCode + " — got: " +
                DescribeEnvelopeErrors(envelope));
        }

        // ---------- suite setup / teardown ----------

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
            LogAssert.ignoreFailingMessages = true;
            // Any probe GameObject a run created must not survive the
            // test — find by name prefix, destroy, and never leave a
            // domain pending a teardown the next test would inherit.
            foreach (var go in UnityEngine.Object
                .FindObjectsByType<GameObject>(FindObjectsSortMode.None)
                .Where(g => g.name.StartsWith(
                    "OpWeaveCliMatrix", StringComparison.Ordinal)))
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
            if (File.Exists(ProbeAssetAbsPath))
            {
                // The probe .cs still exists: deleting it arms one more
                // reload the teardown must cross, or the next fixture
                // inherits a pending compile.
                File.Delete(ProbeAssetAbsPath);
                var meta = ProbeAssetAbsPath + ".meta";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                }
                AssetDatabase.Refresh();
                // Not QuietSettle: the runner's reload lock holds the
                // queued compile, so isCompiling stays true until
                // WaitForDomainReload unlocks it.
                yield return WaitForReloadPending();
                if (ReloadPending())
                {
                    ArmBoundary("teardown-probe-delete");
                    s_domainAlive = true;
                    yield return new WaitForDomainReload();
                    AssertBoundaryOwned("teardown-probe-delete");
                    Assert.That(s_domainAlive, Is.False,
                        "the probe-file teardown did not cross a " +
                        "domain reload");
                }
            }
            LogAssert.ignoreFailingMessages = false;
            Assert.That(
                OpWeaveTreeDigest(),
                Is.EqualTo(
                    SessionState.GetString(TreeDigestKey, "")),
                "Packages/com.opweave.workflow changed on disk during " +
                "the CLI matrix tests");
        }

        // ---------- transport: query, descriptor, listing ----------

        // Transport startup/query/loopback-descriptor rows: the server
        // publishes a usable descriptor, the CLI answers the opweave
        // group listing naming all fourteen §H1 commands, and the
        // descriptor identity is fingerprinted for continuity checks.
        [UnityTest]
        [Timeout(600000)]
        public IEnumerator Transport_QueryDescriptorAndListing_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            var cliPath = FindUnityCli();
            evidence.Add(
                "transport", "unity-cli-resolution", "pass",
                "resolved: " + cliPath);

            var deadline =
                EditorApplication.timeSinceStartup + CliReadyDeadlineSec;
            while (!ServerDescriptorPresent() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
            Assert.That(ServerDescriptorPresent(), Is.True,
                "the pipeline server never published its descriptor at " +
                DescriptorPath);
            var identity = DescriptorIdentity();
            Assert.That(identity, Is.Not.Empty,
                "the published descriptor did not parse");
            evidence.Add(
                "transport", "descriptor-publish", "pass",
                "descriptor present; identity " + identity);

            yield return WaitAgentServiceReady();
            evidence.Add(
                "transport", "agent-service-ready", "pass",
                "get_registry_status published a fresh snapshot");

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
            // The §H4 absence check: no agent-facing approve/resolve/
            // settings command may appear on this surface.
            foreach (var forbidden in new[]
                { "approve", "resolve", "settings", "set_permission" })
            {
                Assert.That(
                    listing.Stdout.Contains(forbidden), Is.False,
                    "the agent surface must not expose '" + forbidden +
                    "' — §H4 keeps approval authority off the agent " +
                    "channel");
            }
            // The bare group listing answers the Pipeline listing
            // shape — {"listedGroup":"opweave","result":{…}} — which
            // carries no {ok} agent envelope at all; the row is
            // recorded without one exactly like the package verbs.
            evidence.AddCli(
                "transport", "unity command opweave (listing)",
                listing, null, "pass",
                note: "all 14 §H1 names listed; no approve/resolve/" +
                    "settings command exposed; listing shape carries " +
                    "no agent envelope");
            evidence.Persist("cli-matrix-transport");
        }

        // ---------- the fourteen-command success matrix ----------

        // Every pinned §H1 command through the real CLI with a
        // structured success envelope and asserted result content —
        // catalog reads, describe provenance, schema/workflow listing,
        // validate → execute → status/logs/list_runs lifecycle, and a
        // no-op migrate.
        [UnityTest]
        [Timeout(900000)]
        public IEnumerator FourteenCommands_SuccessMatrix_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();
            yield return WaitAgentServiceReady();

            string Call(string name, params string[] args) =>
                "unity command opweave " + name + " " +
                string.Join(" ", args);

            // ── 1. search_operations — filter search returns items.
            var search = new CliResult();
            yield return RunCliReadOnly(
                search, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", "unity.GameObjectRef");
            var searchJson = CliJson(search, "search_operations");
            AssertCliSucceeded(search, searchJson, "search_operations");
            var searchItems =
                AgentData(searchJson)["items"] as JArray;
            Assert.That(searchItems, Is.Not.Null.And.Not.Empty,
                "search_operations must return items");
            Assert.That(
                searchItems!.Any(
                    i => (string?)i["id"] == "unity.gameobject.find"),
                Is.True,
                "the search must find unity.gameobject.find");
            evidence.AddCli(
                "command", Call("search_operations",
                    "--producesType unity.GameObjectRef"),
                search, AgentEnvelope(searchJson), "pass");

            // ── 2. describe_operation — full description with
            // provenance (descriptor + implementation fingerprints).
            var describe = new CliResult();
            yield return RunCliReadOnly(
                describe, CliCallTimeoutMs,
                "opweave", "describe_operation",
                "--id", "unity.gameobject.find");
            var describeJson = CliJson(describe, "describe_operation");
            AssertCliSucceeded(
                describe, describeJson, "describe_operation");
            var described = AgentData(describeJson);
            Assert.That((string?)described["id"],
                Is.EqualTo("unity.gameobject.find"));
            var fingerprints = described["fingerprints"] as JObject;
            Assert.That(fingerprints, Is.Not.Null,
                "describe_operation must report provenance " +
                "fingerprints");
            Assert.That(
                (string?)fingerprints!["descriptorHash"],
                Is.Not.Null.And.Not.Empty,
                "the descriptorHash fingerprint must be present");
            evidence.AddCli(
                "command", Call("describe_operation",
                    "--id unity.gameobject.find"),
                describe, AgentEnvelope(describeJson), "pass");

            // ── 3. search_compatible_operations — a typed match query.
            var compat = new CliResult();
            yield return RunCliReadOnly(
                compat, CliCallTimeoutMs,
                "opweave", "search_compatible_operations",
                "--match", "{\"type\":\"unity.GameObjectRef\"}",
                "--direction", "downstream");
            var compatJson =
                CliJson(compat, "search_compatible_operations");
            AssertCliSucceeded(
                compat, compatJson, "search_compatible_operations");
            var matches = AgentData(compatJson)["matches"] as JArray;
            Assert.That(matches, Is.Not.Null,
                "search_compatible_operations must return a matches " +
                "array (possibly empty)");
            evidence.AddCli(
                "command", Call("search_compatible_operations",
                    "--match {\"type\":\"unity.GameObjectRef\"} " +
                    "--direction downstream"),
                compat, AgentEnvelope(compatJson), "pass");

            // ── 4. list_types — the TypeProvider catalog (the §B2
            // "types" member, never "items").
            var types = new CliResult();
            yield return RunCliReadOnly(
                types, CliCallTimeoutMs,
                "opweave", "list_types",
                "--prefix", "unity.");
            var typesJson = CliJson(types, "list_types");
            AssertCliSucceeded(types, typesJson, "list_types");
            var typeItems = AgentData(typesJson)["types"] as JArray;
            Assert.That(typeItems, Is.Not.Null.And.Not.Empty,
                "list_types --prefix unity. must return a non-empty " +
                "types array");
            Assert.That(
                typeItems!.Any(
                    i => (string?)i["id"] == "unity.GameObjectRef"),
                Is.True,
                "list_types must include unity.GameObjectRef");
            evidence.AddCli(
                "command", Call("list_types", "--prefix unity."),
                types, AgentEnvelope(typesJson), "pass");

            // ── 5. get_workflow_schema — the shipped §A2 schema.
            var schema = new CliResult();
            yield return RunCliReadOnly(
                schema, CliCallTimeoutMs,
                "opweave", "get_workflow_schema");
            var schemaJson = CliJson(schema, "get_workflow_schema");
            AssertCliSucceeded(
                schema, schemaJson, "get_workflow_schema");
            var schemaData = AgentData(schemaJson);
            Assert.That(schemaData, Is.Not.Null,
                "get_workflow_schema must return the §A2 schema " +
                "document");
            Assert.That(schemaData.Count, Is.GreaterThan(0),
                "the §A2 schema document must not be empty");
            evidence.AddCli(
                "command", Call("get_workflow_schema"),
                schema, AgentEnvelope(schemaJson), "pass");

            // ── 6. list_workflows — the Assets scan (the §A8
            // "workflows" member, never "items").
            var workflows = new CliResult();
            yield return RunCliReadOnly(
                workflows, CliCallTimeoutMs,
                "opweave", "list_workflows",
                "--folder", "Assets");
            var workflowsJson = CliJson(workflows, "list_workflows");
            AssertCliSucceeded(
                workflows, workflowsJson, "list_workflows");
            Assert.That(
                AgentData(workflowsJson)["workflows"] as JArray,
                Is.Not.Null,
                "list_workflows must return a workflows array");
            evidence.AddCli(
                "command", Call("list_workflows", "--folder Assets"),
                workflows, AgentEnvelope(workflowsJson), "pass");

            // ── 7+8+12+13+11. validate → execute → status/logs →
            // list_runs over a read-only find workflow.
            var probeName =
                "OpWeaveCliMatrix" + Guid.NewGuid().ToString("N");
            var probe = new GameObject(probeName);
            string? runId = null;
            try
            {
                var workflow = FindWorkflow(probeName);

                var validate = new CliResult();
                yield return RunCliReadOnly(
                    validate, CliCallTimeoutMs,
                    "opweave", "validate_workflow",
                    "--workflow", workflow,
                    "--includePlan");
                var validateJson =
                    CliJson(validate, "validate_workflow");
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
                evidence.AddCli(
                    "command",
                    Call("validate_workflow",
                        "--workflow <find> --includePlan"),
                    validate, validateEnvelope, "pass");

                var execute = new CliResult();
                yield return RunCli(
                    execute, CliCallTimeoutMs,
                    "opweave", "execute_workflow",
                    "--workflow", workflow,
                    "--expectedPlanHash", planHash!);
                var executeJson =
                    CliJson(execute, "execute_workflow");
                AssertCliSucceeded(
                    execute, executeJson, "execute_workflow");
                var executeEnvelope = AgentEnvelope(executeJson);
                Assert.That(
                    executeEnvelope["ok"]?.Value<bool>(), Is.True,
                    "execute_workflow: " +
                    DescribeEnvelopeErrors(executeEnvelope));
                runId = (string?)AgentData(executeJson)["runId"];
                Assert.That(runId, Is.Not.Null.And.Not.Empty,
                    "a successful execute_workflow names the Run");
                evidence.AddCli(
                    "command",
                    Call("execute_workflow",
                        "--workflow <find> --expectedPlanHash <hash>"),
                    execute, executeEnvelope, "pass", runId: runId);

                var runBox = new RunStateBox();
                yield return PollRunToDecided(runBox, runId!);
                Assert.That(runBox.State, Is.EqualTo("succeeded"),
                    "the find workflow must succeed — final state " +
                    runBox.State);

                var status = new CliResult();
                yield return RunCliReadOnly(
                    status, CliCallTimeoutMs,
                    "opweave", "get_run_status",
                    "--runId", runId!);
                var statusJson = CliJson(status, "get_run_status");
                AssertCliSucceeded(
                    status, statusJson, "get_run_status");
                var statusData = AgentData(statusJson);
                Assert.That(
                    (string?)statusData["state"],
                    Is.EqualTo("succeeded"));
                Assert.That(
                    statusData["outputs"], Is.Not.Null,
                    "get_run_status must carry the Run's outputs");
                evidence.AddCli(
                    "command",
                    Call("get_run_status", "--runId <run>"),
                    status, AgentEnvelope(statusJson), "pass",
                    runId: runId);

                var logs = new CliResult();
                yield return RunCliReadOnly(
                    logs, CliCallTimeoutMs,
                    "opweave", "get_run_logs",
                    "--runId", runId!,
                    "--level", "info");
                var logsJson = CliJson(logs, "get_run_logs");
                AssertCliSucceeded(logs, logsJson, "get_run_logs");
                Assert.That(
                    AgentData(logsJson)["logs"], Is.Not.Null,
                    "get_run_logs must return the journal entries");
                evidence.AddCli(
                    "command",
                    Call("get_run_logs", "--runId <run> --level info"),
                    logs, AgentEnvelope(logsJson), "pass",
                    runId: runId);

                var runs = new CliResult();
                yield return RunCliReadOnly(
                    runs, CliCallTimeoutMs,
                    "opweave", "list_runs",
                    "--limit", "10",
                    "--workflowId", "example.cli-matrix-find");
                var runsJson = CliJson(runs, "list_runs");
                AssertCliSucceeded(runs, runsJson, "list_runs");
                var runEntries =
                    AgentData(runsJson)["runs"] as JArray;
                Assert.That(
                    runEntries is not null &&
                    runEntries.Any(
                        r => (string?)r["runId"] == runId),
                    Is.True,
                    "list_runs must name the Run it just admitted");
                evidence.AddCli(
                    "command",
                    Call("list_runs",
                        "--limit 10 --workflowId " +
                        "example.cli-matrix-find"),
                    runs, AgentEnvelope(runsJson), "pass",
                    runId: runId);

                // ── 14. migrate_workflow — a current-schema document
                // migrates to itself (no-op changes array).
                var migrate = new CliResult();
                yield return RunCliReadOnly(
                    migrate, CliCallTimeoutMs,
                    "opweave", "migrate_workflow",
                    "--workflow", workflow);
                var migrateJson =
                    CliJson(migrate, "migrate_workflow");
                AssertCliSucceeded(
                    migrate, migrateJson, "migrate_workflow");
                var migrateEnvelope = AgentEnvelope(migrateJson);
                Assert.That(
                    migrateEnvelope["ok"]?.Value<bool>(), Is.True,
                    "migrate_workflow: " +
                    DescribeEnvelopeErrors(migrateEnvelope));
                Assert.That(
                    AgentData(migrateJson)["workflow"], Is.Not.Null,
                    "migrate_workflow must return the migrated " +
                    "document");
                evidence.AddCli(
                    "command", Call("migrate_workflow",
                        "--workflow <find>"),
                    migrate, migrateEnvelope, "pass");

                // ── 11. get_registry_status — snapshot provenance.
                var registry = new CliResult();
                yield return RunCliReadOnly(
                    registry, CliCallTimeoutMs,
                    "opweave", "get_registry_status");
                var registryJson =
                    CliJson(registry, "get_registry_status");
                AssertCliSucceeded(
                    registry, registryJson, "get_registry_status");
                var registryData = AgentData(registryJson);
                Assert.That(
                    (string?)registryData["generationId"],
                    Is.Not.Null.And.Not.Empty,
                    "get_registry_status must name the generation");
                Assert.That(
                    registryData["stale"]?.Value<bool>(), Is.False,
                    "the snapshot must not be stale");
                evidence.AddCli(
                    "command", Call("get_registry_status"),
                    registry, AgentEnvelope(registryJson), "pass");
            }
            finally
            {
                if (probe is not null)
                {
                    UnityEngine.Object.DestroyImmediate(probe);
                }
            }

            // cancel_workflow's success leg lives in the reload test
            // (a queued Run needs an armed compile); here the command's
            // refusal legs already proved the surface answers.
            evidence.Persist("cli-matrix-commands");
        }

        // ---------- structured failure/refusal envelopes ----------

        // Representative typed refusals through the real CLI — each row
        // asserts the {ok:false, errors:[{code,…}]} shape, never just
        // the exit code: OW-OP-001, OW-TYPE-001, OW-RUN-003,
        // OW-RUN-010, OW-API-001 and OW-PERM-001.
        [UnityTest]
        [Timeout(600000)]
        public IEnumerator Refusals_StructuredFailureEnvelopes_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();
            yield return WaitAgentServiceReady();

            // The {ok:...} Agent envelope for one refusal — direct when
            // the result carries it, or recovered from the §H2 item 5
            // lifted Pipeline error channel (COMMAND_FAILED + the
            // serialized envelope inside the exec error details) that
            // the OW-API-* family leaves through.
            JObject EnvelopeOf(CliResult result, string what)
            {
                var json = CliJson(result, what);
                Assert.That(result.TimedOut, Is.False,
                    what + " timed out — " + result.Describe());
                try
                {
                    return AgentEnvelope(json);
                }
                catch (InvalidOperationException)
                {
                    var lifted = LiftedAgentEnvelope(json);
                    Assert.That(lifted, Is.Not.Null,
                        what + ": the CLI reply carries neither a " +
                        "{ok:...} envelope nor a lifted §H2 item 5 " +
                        "error-channel envelope — " + result.Describe());
                    return lifted!;
                }
            }

            // ── OW-OP-001: describe an unknown Operation id.
            var describe = new CliResult();
            yield return RunCliReadOnly(
                describe, CliCallTimeoutMs,
                "opweave", "describe_operation",
                "--id", "no.such.operation");
            var describeEnvelope =
                EnvelopeOf(describe, "describe_operation unknown");
            AssertEnvelopeFailed(
                describeEnvelope, "OW-OP-001",
                "describe_operation of an unknown Operation");
            evidence.AddCli(
                "refusal", "describe_operation --id no.such.operation",
                describe, describeEnvelope, "pass");

            // ── OW-OP-001 via validate: a workflow referencing the
            // unknown Operation refuses at plan time.
            var badWorkflow =
                "{\"schemaVersion\":\"1.0\"," +
                "\"id\":\"example.cli-matrix-bad\"," +
                "\"nodes\":[" +
                "{\"id\":\"start\",\"operation\":\"core.start\"," +
                "\"version\":1}," +
                "{\"id\":\"bogus\",\"operation\":\"no.such.operation\"," +
                "\"version\":1}]," +
                "\"controlEdges\":[" +
                "{\"from\":\"start\",\"fromPort\":\"next\"," +
                "\"to\":\"bogus\"}]}";
            var validate = new CliResult();
            yield return RunCliReadOnly(
                validate, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", badWorkflow);
            var validateEnvelope =
                EnvelopeOf(validate, "validate_workflow unknown op");
            Assert.That(
                validateEnvelope["ok"]?.Value<bool>(), Is.False,
                "a workflow with an unknown Operation must fail " +
                "validation");
            Assert.That(
                EnvelopeErrorCodes(validateEnvelope).Any(
                    c => c == "OW-OP-001" ||
                         c.StartsWith("OW-WF-", StringComparison.Ordinal)),
                Is.True,
                "the refusal must name the unknown Operation or a " +
                "workflow diagnostic — got: " +
                DescribeEnvelopeErrors(validateEnvelope));
            evidence.AddCli(
                "refusal",
                "validate_workflow --workflow <unknown-op>",
                validate, validateEnvelope, "pass");

            // ── OW-TYPE-001: search filtered by an unknown Type id.
            var typed = new CliResult();
            yield return RunCliReadOnly(
                typed, CliCallTimeoutMs,
                "opweave", "search_operations",
                "--producesType", "no.such.Type");
            var typedEnvelope =
                EnvelopeOf(typed, "search_operations unknown type");
            AssertEnvelopeFailed(
                typedEnvelope, "OW-TYPE-001",
                "search_operations filtered by an unknown Type");
            evidence.AddCli(
                "refusal",
                "search_operations --producesType no.such.Type",
                typed, typedEnvelope, "pass");

            // ── OW-RUN-010: status/cancel/logs of a well-formed but
            // unknown runId — the unknown-Run refusal leg.
            foreach (var call in new[]
            {
                new[] { "get_run_status", "--runId", UnknownRunId },
                new[] { "get_run_logs", "--runId", UnknownRunId },
                new[] { "cancel_workflow", "--runId", UnknownRunId },
            })
            {
                var refused = new CliResult();
                yield return RunCliReadOnly(
                    refused, CliCallTimeoutMs,
                    new[] { "opweave" }.Concat(call).ToArray());
                var envelope = EnvelopeOf(
                    refused, call[0] + " unknown runId");
                AssertEnvelopeFailed(
                    envelope, "OW-RUN-010",
                    call[0] + " of an unknown runId");
                evidence.AddCli(
                    "refusal",
                    "unity command opweave " + call[0] +
                        " --runId " + UnknownRunId,
                    refused, envelope, "pass");
            }

            // ── OW-API-001: list_runs without its required limit. The
            // OW-API-* family does not come back as a normal {ok:false}
            // result — SPEC §H2 item 5 lifts it into Pipeline's error
            // channel: the CLI reply is success:false with a
            // COMMAND_FAILED entry and the serialized envelope inside
            // the error details. Assert that channel shape first, then
            // the recovered envelope's typed refusal.
            // The lifted refusal also leaves an [Error] line —
            // DefaultCommandQueue.InvokeDirect logs "Command 'opweave
            // list_runs' failed: {…}" from the command's threadpool
            // callback before the reply reaches the spawned CLI — and
            // this test body's LogScope does not inherit the setup's
            // ignoreFailingMessages (the flag is per-scope), so the
            // expected log must be armed explicitly. It is registered
            // before the call that produces it: the log always precedes
            // the reply RunCli waits for, and the scope's
            // ProcessExpectedLogs consumes it at the next boundary —
            // the same narrow pattern PipelineCommandSurfaceTests uses
            // for this exact channel. No other leg of this test lifts:
            // every remaining refusal answers a normal {ok:false}
            // envelope and logs nothing.
            LogAssert.Expect(LogType.Error, new Regex(
                "Command 'opweave list_runs' failed[\\s\\S]*OW-API-001"));
            var noLimit = new CliResult();
            yield return RunCliReadOnly(
                noLimit, CliCallTimeoutMs,
                "opweave", "list_runs");
            var noLimitJson = CliJson(noLimit, "list_runs missing limit");
            Assert.That(noLimit.TimedOut, Is.False,
                "list_runs missing limit timed out — " +
                noLimit.Describe());
            Assert.That(IsLiftedChannel(noLimitJson), Is.True,
                "an OW-API-* refusal must leave through the Pipeline " +
                "error channel (errors[].code COMMAND_FAILED over " +
                "success:false) — got: " +
                noLimitJson.ToString(Newtonsoft.Json.Formatting.None));
            var noLimitEnvelope = LiftedAgentEnvelope(noLimitJson);
            Assert.That(noLimitEnvelope, Is.Not.Null,
                "the COMMAND_FAILED error details must carry the " +
                "serialized OW-API envelope — " + noLimit.Describe());
            AssertEnvelopeFailed(
                noLimitEnvelope!, "OW-API-001",
                "list_runs missing the required limit");
            evidence.AddCli(
                "refusal", "unity command opweave list_runs (no limit)",
                noLimit, noLimitEnvelope, "pass",
                note: "lifted via the §H2 item 5 COMMAND_FAILED " +
                    "error channel");

            // ── OW-PERM-001: validate a workflow whose package.add
            // source is outside allowedPackageSources (default
            // registry:com.unity.*) — refused before any Plan exists.
            var permWorkflow =
                "{\"schemaVersion\":\"1.0\"," +
                "\"id\":\"example.cli-matrix-perm\"," +
                "\"nodes\":[" +
                "{\"id\":\"start\",\"operation\":\"core.start\"," +
                "\"version\":1}," +
                "{\"id\":\"add\",\"operation\":\"unity.package.add\"," +
                "\"version\":1," +
                "\"parameters\":{\"id\":\"com.example.disallowed\"}}]," +
                "\"controlEdges\":[" +
                "{\"from\":\"start\",\"fromPort\":\"next\"," +
                "\"to\":\"add\"}]}";
            var perm = new CliResult();
            yield return RunCliReadOnly(
                perm, CliCallTimeoutMs,
                "opweave", "validate_workflow",
                "--workflow", permWorkflow);
            var permEnvelope =
                EnvelopeOf(perm, "validate_workflow denied source");
            Assert.That(
                permEnvelope["ok"]?.Value<bool>(), Is.False,
                "a package.add outside allowedPackageSources must " +
                "be refused");
            Assert.That(
                EnvelopeErrorCodes(permEnvelope).Any(
                    c => c == "OW-PERM-001" || c == "OW-OP-006"),
                Is.True,
                "the refusal must be OW-PERM-001 (permission) or " +
                "OW-OP-006 (source policy) — got: " +
                DescribeEnvelopeErrors(permEnvelope));
            evidence.AddCli(
                "refusal",
                "validate_workflow --workflow <disallowed-source>",
                perm, permEnvelope, "pass");

            // ── OW-RUN-003: execute with a deliberately stale
            // expectedPlanHash — planHash mismatch refuses the Run.
            var probeName =
                "OpWeaveCliMatrix" + Guid.NewGuid().ToString("N");
            var probe = new GameObject(probeName);
            try
            {
                var workflow = FindWorkflow(probeName);
                var stale = new CliResult();
                yield return RunCli(
                    stale, CliCallTimeoutMs,
                    "opweave", "execute_workflow",
                    "--workflow", workflow,
                    "--expectedPlanHash", "plan_stale_" +
                        Guid.NewGuid().ToString("N"));
                var staleEnvelope =
                    EnvelopeOf(stale, "execute_workflow stale hash");
                Assert.That(
                    staleEnvelope["ok"]?.Value<bool>(), Is.False,
                    "a stale expectedPlanHash must refuse execution");
                Assert.That(
                    EnvelopeErrorCodes(staleEnvelope).Any(
                        c => c == "OW-RUN-003" ||
                             c.StartsWith("OW-WF-",
                                StringComparison.Ordinal) ||
                             c == "OW-API-001"),
                    Is.True,
                    "the refusal must be OW-RUN-003 (planHash " +
                    "mismatch) or a validation diagnostic — got: " +
                    DescribeEnvelopeErrors(staleEnvelope));
                evidence.AddCli(
                    "refusal",
                    "execute_workflow --expectedPlanHash <stale>",
                    stale, staleEnvelope, "pass");
            }
            finally
            {
                if (probe is not null)
                {
                    UnityEngine.Object.DestroyImmediate(probe);
                }
            }
            evidence.Persist("cli-matrix-refusals");
        }

        // ---------- threading: off-main answers during import hold ----------

        // The off-main trio (get_run_status / get_run_logs / list_runs,
        // MainThreadRequired=false) must answer while synchronous
        // imports hold the Editor main thread — the spawned CLI's
        // answer rides a thread-pool worker, so the process exits
        // inside the hold window.
        [UnityTest]
        [Timeout(600000)]
        public IEnumerator OffMainCommands_AnswerDuringImportHold_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();
            yield return WaitAgentServiceReady();

            var dirRel = "Assets/OpWeaveCliMatrixBusy";
            var dirAbs = Path.Combine(
                ProjectRoot,
                dirRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(dirAbs);
            var assetRel = dirRel + "/hold-payload.bytes";
            var assetAbs = Path.Combine(
                ProjectRoot,
                assetRel.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(assetAbs, new byte[4096]);
            try
            {
                AssetDatabase.ImportAsset(
                    assetRel, ImportAssetOptions.ForceSynchronousImport);

                // Spawn the off-main query, then hold the main thread
                // with repeated synchronous imports while watching for
                // the process to exit — if the answer waited on the
                // main thread, the hold would outlast it.
                var cli = FindUnityCli();
                var psi = new System.Diagnostics.ProcessStartInfo(cli)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.StandardOutputEncoding = s_utf8;
                psi.StandardErrorEncoding = s_utf8;
                psi.Environment["UNITY_NON_INTERACTIVE"] = "1";
                psi.Environment["UNITY_FORMAT"] = "json";
                foreach (var arg in new[]
                {
                    "command", "--json", "--no-banner",
                    "--non-interactive", "--quiet", "--color", "never",
                    "--project-path", ProjectRoot,
                    "opweave", "get_run_status",
                    "--runId", UnknownRunId,
                })
                {
                    psi.ArgumentList.Add(arg);
                }
                var process = System.Diagnostics.Process.Start(psi)!;
                try
                {
                    var answeredWhileBusy = false;
                    var deadline =
                        EditorApplication.timeSinceStartup + 15.0;
                    var stamp = 0;
                    while (!answeredWhileBusy &&
                           EditorApplication.timeSinceStartup < deadline)
                    {
                        using (var stream = new FileStream(
                            assetAbs, FileMode.Open, FileAccess.Write,
                            FileShare.None))
                        {
                            stream.WriteByte((byte)(stamp++ & 0xFF));
                        }
                        AssetDatabase.ImportAsset(
                            assetRel,
                            ImportAssetOptions.ForceSynchronousImport);
                        answeredWhileBusy = process.HasExited;
                    }
                    Assert.That(answeredWhileBusy, Is.True,
                        "get_run_status did not answer while " +
                        "synchronous imports held the main thread " +
                        "(the off-main answer must not wait for the " +
                        "main thread)");
                    var stdout =
                        process.StandardOutput.ReadToEnd();
                    var result = new CliResult
                    {
                        ExitCode = process.ExitCode,
                        Stdout = stdout,
                    };
                    var json = CliJson(result, "busy get_run_status");
                    var envelope = AgentEnvelope(json);
                    // The well-formed-but-unknown runId answers as a
                    // typed OW-RUN-010 refusal — an answer is the
                    // proof, whichever leg the envelope takes.
                    Assert.That(envelope["ok"], Is.Not.Null,
                        "the busy-window answer must be a structured " +
                        "envelope — " +
                        json.ToString(Newtonsoft.Json.Formatting.None));
                    evidence.AddCli(
                        "threading",
                        "unity command opweave get_run_status " +
                            "(main-thread import hold)",
                        result, envelope, "pass",
                        note: "process exited inside the " +
                            "synchronous-import hold");
                }
                finally
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill();
                        }
                    }
                    catch (Exception) { /* already gone */ }
                    process.Dispose();
                }
            }
            finally
            {
                if (File.Exists(assetAbs))
                {
                    File.Delete(assetAbs);
                }
                if (File.Exists(assetAbs + ".meta"))
                {
                    File.Delete(assetAbs + ".meta");
                }
                if (Directory.Exists(dirAbs))
                {
                    Directory.Delete(dirAbs, true);
                }
                if (File.Exists(dirAbs + ".meta"))
                {
                    File.Delete(dirAbs + ".meta");
                }
                AssetDatabase.Refresh();
            }
            evidence.Persist("cli-matrix-threading");
        }

        // ---------- domain reload: cancel acceptance + recovery ----------

        // A queued Run accepts exactly one cancel (the acceptance leg);
        // the reload the probe file forces is crossed at the sanctioned
        // boundary, after which the descriptor keeps the same port +
        // evalToken fingerprint, the Agent service answers again
        // (recovery), the cancelled Run reads back as cancelled, and a
        // second cancel refuses OW-RUN-014 on the now-terminal Run.
        //
        // The cancellable window is deterministic, not compile-timing
        // dependent: a mutating SENTINEL Run is admitted ahead of the
        // target while the probe-file compile holds the §E2 item 4
        // start gate closed. While the compile is in flight neither
        // Run can start; after the reload the sentinel — the oldest
        // queued Run — would start first anyway, so the target's
        // cancel can never lose a race against a trivial run's finish.
        // A journaled cancel also makes the Run unstartable:
        // FirstStartable skips CancelRequested and
        // ProcessInactiveCancels ends it before the gate can pick it.
        // The cancel itself lands while the target is OBSERVED
        // non-terminal — an early terminal transition is diagnosed as
        // harness setup failure, never misread as a cancel refusal.
        [UnityTest]
        [Timeout(900000)]
        public IEnumerator DomainReload_CancelAndRecovery_ViaUnityCli()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();
            yield return WaitAgentServiceReady();

            var identityBefore = DescriptorIdentity();
            Assert.That(identityBefore, Is.Not.Empty,
                "no descriptor identity before the reload");

            // Arm a compile — the §E2 item 4 start gate stays closed
            // while it is in flight, so queued Runs cannot start.
            Directory.CreateDirectory(
                Path.GetDirectoryName(ProbeAssetAbsPath)!);
            File.WriteAllText(
                ProbeAssetAbsPath,
                "// reload probe written and deleted by " +
                "CliCommandMatrixTests\n" +
                "internal static class CliMatrixReloadProbe {}\n");
            AssetDatabase.Refresh();
            yield return WaitForReloadPending();
            Assert.That(ReloadPending(), Is.True,
                ReloadTimeoutMessage("the probe-file compile"));

            // The sentinel: a mutating Run queued AHEAD of the target.
            // Its unity.script.compile step keeps it active once
            // running (Waitable on the requested compile), so even
            // after the probe compile ends the start gate stays held —
            // the target queued behind it can never start first.
            var sentinel = new CliResult();
            yield return RunCli(
                sentinel, CliCallTimeoutMs,
                "opweave", "execute_workflow",
                "--workflow", CompileSentinelWorkflow());
            var sentinelJson = CliJson(sentinel, "execute_workflow sentinel");
            var sentinelEnvelope = AgentEnvelope(sentinelJson);
            Assert.That(
                sentinelEnvelope["ok"]?.Value<bool>(), Is.True,
                "the sentinel execute_workflow must admit a Run — " +
                DescribeEnvelopeErrors(sentinelEnvelope));
            var sentinelId =
                (string?)AgentData(sentinelJson)["runId"];
            Assert.That(sentinelId, Is.Not.Null.And.Not.Empty);
            evidence.AddCli(
                "reload",
                "execute_workflow --workflow <compile sentinel>",
                sentinel, sentinelEnvelope, "pass",
                runId: sentinelId);

            // The target: queued behind the sentinel (--queue admits a
            // second mutating Run while one is already active).
            string? runId = null;
            var goName =
                "OpWeaveCliMatrix" + Guid.NewGuid().ToString("N");
            var execute = new CliResult();
            yield return RunCli(
                execute, CliCallTimeoutMs,
                "opweave", "execute_workflow",
                "--workflow", CreateWorkflow(goName),
                "--queue");
            var executeJson = CliJson(execute, "execute_workflow");
            var executeEnvelope = AgentEnvelope(executeJson);
            Assert.That(
                executeEnvelope["ok"]?.Value<bool>(), Is.True,
                "execute_workflow during the compile window: " +
                DescribeEnvelopeErrors(executeEnvelope));
            runId = (string?)AgentData(executeJson)["runId"];
            Assert.That(runId, Is.Not.Null.And.Not.Empty);
            evidence.AddCli(
                "reload", "execute_workflow --workflow <create> " +
                    "--queue (behind sentinel)",
                execute, executeEnvelope, "pass", runId: runId);

            // Observe the target's state before cancelling — the
            // §E8 feed needs a frame to publish the admitted Run.
            var observed = new RunStateBox();
            yield return PollRunStateObserved(observed, runId!);
            Assert.That(observed.State, Is.Not.Empty,
                "get_run_status never reported the admitted Run — " +
                "harness setup failure (the §E8 feed stalled)");
            Assert.That(
                observed.State,
                Is.EqualTo("queued").Or.EqualTo("running")
                    .Or.EqualTo("suspended"),
                "the Run must still be non-terminal when its cancel " +
                "lands — got " + observed.State + "; a terminal state " +
                "here is harness setup failure (the §E2 gate opened " +
                "early), not a cancel refusal");
            evidence.Add(
                "reload", "pre-cancel run state", "pass",
                "run " + runId + " observed " + observed.State);

            var cancel = new CliResult();
            yield return RunCli(
                cancel, CliCallTimeoutMs,
                "opweave", "cancel_workflow",
                "--runId", runId!,
                "--reason", "cli-matrix-cancel-probe");
            var cancelJson = CliJson(cancel, "cancel_workflow");
            var cancelEnvelope = AgentEnvelope(cancelJson);
            Assert.That(
                cancelEnvelope["ok"]?.Value<bool>(), Is.True,
                "the queued Run must accept one cancel — " +
                DescribeEnvelopeErrors(cancelEnvelope) + " (Run " +
                runId + "; observed state before the call was \"" +
                observed.State + "\")");
            Assert.That(
                (string?)AgentData(cancelJson)["state"],
                Is.EqualTo("queued").Or.EqualTo("running")
                    .Or.EqualTo("suspended"),
                "cancel_workflow reports the non-terminal state at " +
                "request time");
            Assert.That(
                AgentData(cancelJson)["cancelRequested"]?
                    .Value<bool>(), Is.True,
                "cancel_workflow must report cancelRequested");
            evidence.AddCli(
                "command", "cancel_workflow --runId <queued> " +
                    "(acceptance leg)",
                cancel, cancelEnvelope, "pass", runId: runId);

            // Retire the sentinel the same Agent-legal way: first read
            // its state (which also proves the §E8 feed delivered it),
            // then cancel it only while it is still non-terminal — the
            // journaled request is processed on the next Tick (or after
            // §F4 resumes a Suspended Run across the reload). A sentinel
            // that already ended on its own is a clean scaffold finish;
            // only a non-terminal leftover would leak the start gate.
            var sentinelObserved = new RunStateBox();
            yield return PollRunStateObserved(
                sentinelObserved, sentinelId!);
            Assert.That(sentinelObserved.State, Is.Not.Empty,
                "get_run_status never reported the admitted sentinel " +
                "Run — harness setup failure (the §E8 feed stalled); " +
                "the scaffold cannot be retired deterministically");
            var sentinelTerminal =
                sentinelObserved.State == "succeeded" ||
                sentinelObserved.State == "failed" ||
                sentinelObserved.State == "cancelled" ||
                sentinelObserved.State == "needs_review" ||
                sentinelObserved.State == "awaiting_approval";
            if (sentinelTerminal)
            {
                evidence.Add(
                    "reload", "sentinel already terminal", "pass",
                    "sentinel " + sentinelId + " settled " +
                    sentinelObserved.State + " before its retire " +
                    "cancel");
            }
            else
            {
                var sentinelCancel = new CliResult();
                yield return RunCli(
                    sentinelCancel, CliCallTimeoutMs,
                    "opweave", "cancel_workflow",
                    "--runId", sentinelId!,
                    "--reason", "cli-matrix-sentinel-retire");
                var sentinelCancelJson =
                    CliJson(sentinelCancel, "cancel_workflow sentinel");
                var sentinelCancelEnvelope =
                    AgentEnvelope(sentinelCancelJson);
                var accepted =
                    sentinelCancelEnvelope["ok"]?.Value<bool>() == true;
                // The sentinel may legitimately reach terminal between
                // the observation and the cancel — OW-RUN-014 then is
                // a clean scaffold finish, not a refusal defect.
                var alreadyTerminal =
                    EnvelopeErrorCodes(sentinelCancelEnvelope)
                        .Contains("OW-RUN-014");
                Assert.That(
                    accepted || alreadyTerminal, Is.True,
                    "the sentinel cancel must be accepted on a " +
                    "non-terminal Run or refuse OW-RUN-014 on one that " +
                    "just ended (observed \"" +
                    sentinelObserved.State + "\") — " +
                    DescribeEnvelopeErrors(sentinelCancelEnvelope));
                evidence.AddCli(
                    "reload", "cancel_workflow --runId <sentinel> " +
                        "(retire scaffold)",
                    sentinelCancel, sentinelCancelEnvelope, "pass",
                    runId: sentinelId,
                    note: accepted
                        ? "accepted (" +
                            (string?)(
                                sentinelCancelEnvelope["data"]
                                    as JObject)?["state"] + ")"
                        : "sentinel already terminal");
            }

            // Cross the reload the probe file armed. Everything the
            // post-reload leg needs rides SessionState or the evidence
            // file — the crossing rebuilds every local (UTF restores
            // only the enumerator PC), so nothing is trusted across.
            SessionState.SetString(RunIdKey, runId!);
            SessionState.SetString(SentinelRunIdKey, sentinelId!);
            SessionState.SetString(IdentityKey, identityBefore);
            var evidencePath = evidence.Persist("cli-matrix-reload");
            SessionState.SetString(EvidencePathKey, evidencePath);
            yield return WaitForReloadPending();
            ArmBoundary("probe-compile");
            s_domainAlive = true;
            yield return new WaitForDomainReload();
            AssertBoundaryOwned("probe-compile");
            Assert.That(s_domainAlive, Is.False,
                "the probe-file compile did not cross a domain reload");
            evidence = CliEvidence.Load(
                SessionState.GetString(EvidencePathKey, ""));
            runId = SessionState.GetString(RunIdKey, "");
            sentinelId = SessionState.GetString(SentinelRunIdKey, "");
            identityBefore = SessionState.GetString(IdentityKey, "");
            Assert.That(runId, Is.Not.Null.And.Not.Empty,
                "the cancelled runId did not survive the reload");
            Assert.That(sentinelId, Is.Not.Null.And.Not.Empty,
                "the sentinel runId did not survive the reload");
            evidence.Add(
                "reload", "domain-reload-crossing", "pass",
                "WaitForDomainReload boundary crossed");

            yield return WaitAgentServiceReady();
            var identityAfter = DescriptorIdentity();
            Assert.That(identityAfter, Is.EqualTo(identityBefore),
                "the loopback descriptor must keep the same port + " +
                "evalToken across the reload — before " +
                identityBefore + ", after " + identityAfter);
            evidence.Add(
                "reload", "descriptor-continuity", "pass",
                identityAfter);

            // The cancelled Run must read back as cancelled after the
            // recovery — the journal survived the crossing.
            var runBox = new RunStateBox();
            yield return PollRunToDecided(runBox, runId!);
            Assert.That(runBox.State, Is.EqualTo("cancelled"),
                "the cancelled Run must settle cancelled — final " +
                "state " + runBox.State);
            evidence.Add(
                "reload", "post-reload run-state", "pass",
                "run " + runId + " cancelled");

            // The sentinel must reach a decided state too — never a
            // Suspended/active leftover that would hold the §E2 start
            // gate for the rest of the session. Its journaled cancel
            // makes Cancelled the expected end, but any decided state
            // is acceptable for the scaffold.
            var sentinelBox = new RunStateBox();
            yield return PollRunToDecided(sentinelBox, sentinelId!);
            Assert.That(sentinelBox.State, Is.Not.Empty,
                "the sentinel Run never reached a decided state — " +
                "a non-terminal leftover would leak the §E2 start " +
                "gate to every later test");
            evidence.Add(
                "reload", "post-reload sentinel-state", "pass",
                "sentinel " + sentinelId + " settled " +
                sentinelBox.State);

            // A second cancel on the terminal Run refuses OW-RUN-014.
            var recancel = new CliResult();
            yield return RunCliReadOnly(
                recancel, CliCallTimeoutMs,
                "opweave", "cancel_workflow",
                "--runId", runId!);
            var recancelJson =
                CliJson(recancel, "cancel_workflow terminal");
            var recancelEnvelope = AgentEnvelope(recancelJson);
            AssertEnvelopeFailed(
                recancelEnvelope, "OW-RUN-014",
                "cancel_workflow on the terminal Run");
            evidence.AddCli(
                "refusal",
                "cancel_workflow --runId <terminal> (OW-RUN-014)",
                recancel, recancelEnvelope, "pass", runId: runId);

            // The created GameObject (if the Run somehow started) is
            // cleaned by the teardown's name-prefix sweep.
            evidence.Persist("cli-matrix-reload");
        }
    }
}
