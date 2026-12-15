#nullable enable

// T-W4.6-15 [Core]: compile-row-decisions.json is the exact row-decision
// table for the deferred unity.script.compile matrix cells. It records
// journal-determined branching separately from the still-unratified
// cross-process compile-completion question. These tests validate the
// table mechanically without executing Unity or asserting any owner-
// unresolved terminal behavior.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace OpWeave.Core.Tests
{
    [TestFixture]
    internal sealed class CompileRowDecisionTableTests
    {
        private static readonly string[] RequiredColumns =
        {
            "row_id", "manifest_cell", "attribution", "ordered_boundary",
            "mutation_truth", "pre_kill_tail", "injection", "contract_branch",
            "first_recovery_action", "expected_verdict", "coverage_status",
            "terminal_assertions", "evidence_required", "dependency", "notes",
        };

        private static readonly string[] RestartModes =
        {
            "same-session", "new-session", "process",
        };

        private static string TablePath()
        {
            var probe = new DirectoryInfo(
                Path.GetDirectoryName(
                    typeof(CompileRowDecisionTableTests).Assembly.Location)!);
            while (probe is not null)
            {
                var candidate = Path.Combine(
                    probe.FullName, "Packages", "com.opweave.workflow",
                    "Tests", "Core", "AttributionDurabilityFaults",
                    "compile-row-decisions.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                probe = probe.Parent;
            }
            throw new FileNotFoundException(
                "compile-row-decisions.json not found above " +
                typeof(CompileRowDecisionTableTests).Assembly.Location);
        }

        private static JObject LoadTable()
        {
            return JObject.Parse(File.ReadAllText(TablePath()));
        }

        private static JArray Rows(JObject table)
        {
            return (JArray)table["rows"]!;
        }

        private static string CellKey(JObject row)
        {
            var cell = (JObject)row["manifest_cell"]!;
            return (string)cell["faultPoint"]! + "|" +
                (string)cell["restartMode"]!;
        }

        private static HashSet<string> Vocabulary(JObject table, string name)
        {
            var vocabularies = (JObject)table["controlledVocabularies"]!;
            var values = (JObject)vocabularies[name]!;
            foreach (var property in values.Properties())
            {
                Assert.That((string?)property.Value, Is.Not.Null.And.Not.Empty,
                    "every controlled vocabulary entry must carry a definition: " + name);
            }
            return new HashSet<string>(
                values.Properties().Select(property => property.Name), StringComparer.Ordinal);
        }

        [Test]
        public void Schema_HasRequiredColumnsAndControlledVocabulary()
        {
            var table = LoadTable();
            Assert.That((int)table["formatVersion"]!, Is.EqualTo(1));
            Assert.That((string?)table["id"],
                Is.EqualTo("T-W4.6-15-compile-row-decisions"));
            Assert.That((string?)table["operation"],
                Is.EqualTo("unity.script.compile"));

            var columns = ((JArray)table["columns"]!).Select(t => (string)t!).ToArray();
            Assert.That(columns, Is.EqualTo(RequiredColumns),
                "the schema column list is the contract consumers validate");

            var manifest = FaultInjectionManifest.Load();
            var verdicts = new HashSet<string>(
                ((JArray)table["verdictVocabulary"]!).Select(t => (string)t!),
                StringComparer.Ordinal);
            foreach (var verdict in manifest.Verdicts)
            {
                Assert.That(verdicts, Does.Contain(verdict),
                    "the row table vocabulary must cover the manifest verdict vocabulary");
            }
            Assert.That(verdicts, Does.Contain("undecided"),
                "undecided is reserved for unresolved evidence, not used to hide journal branching");

            var statuses = new HashSet<string>(
                ((JArray)table["coverageStatusVocabulary"]!).Select(t => (string)t!),
                StringComparer.Ordinal);
            var attribution = Vocabulary(table, "attribution");
            Assert.That(attribution, Is.EquivalentTo(new[]
            {
                "owned", "external", "unknown/degraded", "process-unknown",
                "not-applicable-no-mutation",
            }));
            var mutationTruth = Vocabulary(table, "mutationTruth");
            Assert.That(mutationTruth, Is.EquivalentTo(new[]
            {
                "none", "request-not-escaped", "request-unknown", "request-escaped",
                "compile-completed", "compile-failed",
            }));
            var firstActions = Vocabulary(table, "firstRecoveryAction");
            Assert.That(firstActions, Is.EquivalentTo(new[]
            {
                "none/queued-start", "execute attempt+1", "poll same attempt",
                "adopt outputs", "needs-review", "continue next step",
                "none/terminal-already-durable",
            }));
            var injectionKinds = Vocabulary(table, "injectionKind");
            Assert.That(injectionKinds, Is.EquivalentTo(new[]
            {
                "controlled-journal-state", "real-domain-reload", "real-process-kill",
                "real-process-kill+controlled-request-barrier",
                "real-process-kill+controlled-journal-write-barrier",
                "real-process-kill+controlled-post-commit-flush-barrier",
                "control-no-kill",
            }));
            var tailTypes = Vocabulary(table, "preKillTailType");
            Assert.That(tailTypes, Is.EquivalentTo(new[]
            {
                "run_accepted", "step_started", "step_waiting", "step_succeeded",
            }));
            Assert.That((string?)((JObject)table["fieldSemantics"]!)["productionCausal"],
                Does.Contain("production-plausible"));
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rowToken in Rows(table))
            {
                var row = (JObject)rowToken;
                foreach (var column in RequiredColumns)
                {
                    Assert.That(row[column], Is.Not.Null,
                        "missing required column " + column + " in " + row["row_id"]);
                }
                var id = (string)row["row_id"]!;
                Assert.That(ids.Add(id), Is.True, "duplicate row_id " + id);

                var cell = (JObject)row["manifest_cell"]!;
                Assert.That((string?)cell["operation"],
                    Is.EqualTo("unity.script.compile"), id);
                Assert.That(manifest.FaultPoints,
                    Does.Contain((string)cell["faultPoint"]!), id);
                Assert.That(RestartModes,
                    Does.Contain((string)cell["restartMode"]!), id);
                Assert.That(verdicts,
                    Does.Contain((string)row["expected_verdict"]!), id);
                Assert.That(statuses,
                    Does.Contain((string)row["coverage_status"]!), id);
                Assert.That(((JArray)row["terminal_assertions"]!).Count,
                    Is.GreaterThan(0), id);
                Assert.That(((JArray)row["evidence_required"]!).Count,
                    Is.GreaterThan(0), id);
                Assert.That((string?)row["dependency"], Is.Not.Null.And.Not.Empty, id);
                Assert.That((string?)row["ordered_boundary"], Is.Not.Null.And.Not.Empty, id);
                Assert.That((string?)row["contract_branch"], Is.Not.Null.And.Not.Empty, id);
                Assert.That((string?)row["first_recovery_action"], Is.Not.Null.And.Not.Empty, id);

                Assert.That(attribution, Does.Contain((string)row["attribution"]!), id);
                Assert.That(mutationTruth, Does.Contain((string)row["mutation_truth"]!), id);
                Assert.That(firstActions,
                    Does.Contain((string)row["first_recovery_action"]!), id);
                var tail = (JObject)row["pre_kill_tail"]!;
                Assert.That(tailTypes, Does.Contain((string)tail["type"]!), id);
                var injection = (JObject)row["injection"]!;
                var kind = (string)injection["kind"]!;
                Assert.That(injectionKinds, Does.Contain(kind), id);
                Assert.That(injection["production_causal"]!.Type,
                    Is.EqualTo(JTokenType.Boolean), id);
                var productionCausal = injection["production_causal"]!.Value<bool>();
                if (kind.Contains("+controlled-", StringComparison.Ordinal))
                {
                    Assert.That(productionCausal, Is.False,
                        id + ": a controlled timing barrier is not production-causal arrangement evidence");
                }
                else
                {
                    Assert.That(productionCausal, Is.True,
                        id + ": unbarriered rows represent production-plausible ordering");
                }
            }
        }

        [Test]
        public void NoKillControlEvidence_MatchesWhatTheHarnessCollects()
        {
            var table = LoadTable();
            var row = Rows(table).Cast<JObject>().Single(
                item => (string)item["row_id"]! == "C-PK-000-P");
            var evidence = ((JArray)row["evidence_required"]!).Select(t => (string)t!).ToArray();
            var joined = string.Join("\n", evidence);
            Assert.That(joined, Does.Contain("arrange-complete.json"));
            Assert.That(joined, Does.Contain("durableCompileEvents"));
            Assert.That(joined, Does.Contain("postcontrol-journal.ndjson"));
            Assert.That(joined, Does.Contain("precontrol/postcontrol hash census"));
            Assert.That(joined, Does.Contain("not applicable to this no-kill control"),
                "kill/verify-only artifacts must be explicitly non-applicable rather than silently required");
            Assert.That(evidence.Any(item =>
                    item.Contains("ready-to-kill", StringComparison.Ordinal) &&
                    !item.Contains("not applicable", StringComparison.Ordinal)),
                Is.False,
                "a no-kill control must not require a kill checkpoint as applicable evidence");
            Assert.That(evidence.Any(item =>
                    item.Contains("verify-evidence", StringComparison.Ordinal) &&
                    !item.Contains("not applicable", StringComparison.Ordinal)),
                Is.False,
                "a no-kill control must not require successor evidence as applicable evidence");
        }

        [Test]
        public void EveryCompileManifestCell_HasAtLeastOneExactRow()
        {
            var table = LoadTable();
            var rowCells = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in Rows(table))
            {
                rowCells.Add(CellKey((JObject)row));
            }

            var manifest = FaultInjectionManifest.Load();
            var compile = manifest.Operations.Single(
                op => op.Id == "unity.script.compile");
            var missing = new List<string>();
            foreach (var item in manifest.Cells())
            {
                if (item.op != compile || item.cell.Status == "missing")
                {
                    continue;
                }
                var key = item.fault + "|" + item.mode;
                if (!rowCells.Contains(key))
                {
                    missing.Add(key);
                }
            }
            Assert.That(missing, Is.Empty,
                "every existing compile manifest cell must be traceable to an exact row");
        }

        [Test]
        public void JournalBranching_RowsDoNotContradictDurableTailSemantics()
        {
            var table = LoadTable();
            foreach (var rowToken in Rows(table))
            {
                var row = (JObject)rowToken;
                var id = (string)row["row_id"]!;
                var tail = (JObject)row["pre_kill_tail"]!;
                var tailType = (string)tail["type"]!;
                var action = (string)row["first_recovery_action"]!;
                var verdict = (string)row["expected_verdict"]!;
                var dependency = (string)row["dependency"]!;
                var mode = (string)((JObject)row["manifest_cell"]!)["restartMode"]!;

                if (tailType == "step_started")
                {
                    Assert.That(action, Is.EqualTo("execute attempt+1"), id);
                    Assert.That(verdict, Is.EqualTo("reexecute"), id);
                }
                else if (tailType == "step_waiting")
                {
                    Assert.That(action, Is.EqualTo("poll same attempt"), id);
                    Assert.That(verdict, Is.EqualTo("resume"), id);
                    if (mode == "process")
                    {
                        Assert.That(
                            dependency.Contains("spike-required:") ||
                            dependency.Contains("spec-gap-required"),
                            Is.True,
                            id + " must not claim the real process boundary from contract alone");
                    }
                }
                else if (tailType == "step_succeeded")
                {
                    Assert.That(verdict, Is.EqualTo("resume"), id);
                    Assert.That(action, Is.Not.EqualTo("execute attempt+1"), id);
                }
            }
        }

        [Test]
        public void CrossProcessPositiveProofTimeout_IsExplicit()
        {
            var table = LoadTable();
            var positiveProofRows = new[]
            {
                "C-POST-002-P", "C-OUT-001-P", "C-JA-002-P",
                "C-PK-002-P", "C-PK-003-P", "C-PK-004-P",
            };
            var byId = Rows(table).Cast<JObject>().ToDictionary(
                row => (string)row["row_id"]!, StringComparer.Ordinal);
            foreach (var id in positiveProofRows)
            {
                Assert.That(byId, Does.ContainKey(id));
                var row = byId[id];
                Assert.That((string?)row["dependency"],
                    Does.Not.Contain("spec-gap-required"), id);
                var assertions = string.Join("\n",
                    ((JArray)row["terminal_assertions"]!).Select(t => (string)t!));
                Assert.That(assertions.ToLowerInvariant(),
                    Does.Contain("ow-run-004"), id);
            }

            var semantics = (string?)((JObject)table["semantics"]!)["crossProcessPositiveProofRule"];
            Assert.That(semantics, Does.Contain("not positive proof"));
            Assert.That(semantics, Does.Contain("OW-RUN-004 NeedsReview"));
        }

        [Test]
        public void NoRequestRow_UsesPostFsyncPreExecuteBarrierWithoutClaimingExecution()
        {
            var table = LoadTable();
            var row = Rows(table).Cast<JObject>().Single(
                item => (string)item["row_id"]! == "C-PK-001-P");
            Assert.That((string?)row["coverage_status"],
                Is.EqualTo("blocked-pending-spike"),
                "the corrected harness must not claim execution before real Editor evidence exists");
            Assert.That((string?)row["ordered_boundary"],
                Does.Contain("step_started write and Flush(flushToDisk: true) are forwarded"));
            Assert.That((string?)row["ordered_boundary"],
                Does.Contain("before RunLoop can invoke Execute"));
            var injection = (JObject)row["injection"]!;
            Assert.That((string?)injection["kind"],
                Is.EqualTo("real-process-kill+controlled-post-commit-flush-barrier"));
            Assert.That((string?)row["first_recovery_action"],
                Is.EqualTo("execute attempt+1"));
            Assert.That((string?)row["expected_verdict"], Is.EqualTo("reexecute"));
            Assert.That((string?)row["dependency"],
                Is.EqualTo("spike-required:PK-NO-REQUEST"));
            var evidence = string.Join("\n",
                ((JArray)row["evidence_required"]!).Select(token => (string)token!));
            Assert.That(evidence, Does.Contain("appendReturned=false"));
            Assert.That((string?)row["notes"], Does.Not.Contain("unsupported"));
        }

        [Test]
        public void CompileCells_RemainDeferredWithCorrectedJournalVerdicts()
        {
            var manifest = FaultInjectionManifest.Load();
            var compile = manifest.Operations.Single(
                op => op.Id == "unity.script.compile");

            var expectedBoundaryVerdicts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["preflight"] = "reexecute",
                ["journal-append"] = "undecided",
                ["pre-mutation"] = "reexecute",
                ["post-mutation"] = "undecided",
                ["outcome-publish"] = "resume",
                ["cache-write"] = "resume",
            };
            foreach (var pair in expectedBoundaryVerdicts)
            {
                foreach (var mode in RestartModes)
                {
                    var cell = compile.Cells[pair.Key][mode];
                    Assert.That(cell.Verdict, Is.EqualTo(pair.Value),
                        pair.Key + "/" + mode);
                    Assert.That(cell.Status, Is.EqualTo("deferred"),
                        pair.Key + "/" + mode + " must not claim execution before real harness evidence exists");
                    Assert.That(cell.Harness, Is.Null,
                        pair.Key + "/" + mode + " must not name a harness while deferred");
                    Assert.That(cell.Reason, Is.Not.Null.And.Not.Empty,
                        pair.Key + "/" + mode + " must carry a precise deferral reason");
                }
            }

            var domainReload = compile.Cells["domain-reload"]["same-session"];
            Assert.That(domainReload.Verdict, Is.EqualTo("resume"));
            Assert.That(domainReload.Status, Is.EqualTo("deferred"));
            Assert.That(domainReload.Harness, Is.Null);
            Assert.That(domainReload.Reason, Is.Not.Null.And.Not.Empty);

            var processKill = compile.Cells["process-kill"]["process"];
            Assert.That(processKill.Verdict, Is.EqualTo("undecided"));
            Assert.That(processKill.Status, Is.EqualTo("deferred"));
            Assert.That(processKill.Harness, Is.Null);
            Assert.That(processKill.Reason, Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public void Undecided_IsOnlyADeferredPlaceholderAcrossTheManifest()
        {
            var manifest = FaultInjectionManifest.Load();
            foreach (var item in manifest.Cells())
            {
                if (item.cell.Verdict != "undecided")
                {
                    continue;
                }
                Assert.That(item.cell.Status, Is.EqualTo("deferred"),
                    item.op.Id + " " + item.fault + "/" + item.mode +
                    ": undecided is a deferral marker, never an executed recovery verdict");
                Assert.That(item.cell.Harness, Is.Null,
                    item.op.Id + " " + item.fault + "/" + item.mode +
                    ": an undecided cell must not claim harness coverage");
                Assert.That(item.cell.Reason, Is.Not.Null.And.Not.Empty,
                    item.op.Id + " " + item.fault + "/" + item.mode +
                    ": an undecided cell must name its exact-row split");
            }
        }
    }
}
