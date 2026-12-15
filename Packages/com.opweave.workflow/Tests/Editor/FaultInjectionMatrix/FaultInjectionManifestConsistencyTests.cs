#nullable enable

// T-W4.6-14 [Edit] tests: local:T-W4.6-14:manifest-consistency — the
// shipped Operation registry against the fault-injection coverage
// manifest. Every [OpWeaveOperation] the package ships must appear in
// the manifest exactly once — as a covered mutation Operation or an
// explicitly excluded one — with the idempotency and execution mode the
// descriptor declares, so a new or re-classified Operation can never
// silently fall out of the interruption matrix. The cell verdicts must
// be consistent with the declared policy: an Idempotent row never
// claims "adopted" (no Reconcile ever runs for it), and every verdict
// name is one the manifest's own vocabulary defines.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Operations;
using OpWeave.Operations;

namespace OpWeave.UnityAdapter.Tests
{
    [TestFixture]
    internal sealed class FaultInjectionManifestConsistencyTests
    {
        // The manifest's resolved path — the test project mounts the
        // package from file:../../Packages/com.opweave.workflow, so a
        // ProjectRoot/Packages/... guess does not exist; resolve the
        // package the way the production installer does (PackageInfo
        // first, the development layout as the fallback — the same
        // pattern AgentApiThreeGroupE2ETests.WorkflowSchemaPath uses).
        private static string ManifestPath()
        {
            var info = UnityEditor.PackageManager.PackageInfo
                .FindForAssembly(typeof(OpenSceneOperation).Assembly);
            var packageRoot = info?.resolvedPath;
            return Path.Combine(
                string.IsNullOrEmpty(packageRoot)
                    ? Path.Combine(
                        RunnerHostFixture.ProjectRoot,
                        "Packages", "com.opweave.workflow")
                    : packageRoot!,
                "Tests", "Core", "FaultInjectionMatrix",
                "fault-injection-matrix.json");
        }

        private static JObject Manifest()
        {
            var path = ManifestPath();
            Assert.IsTrue(File.Exists(path),
                "the fault-injection manifest is missing: " + path);
            var parsed = JObject.Parse(File.ReadAllText(path));
            return parsed;
        }

        // Every standard Operation the shipped adapter assembly declares —
        // the attribute is the registry's own discovery key (SPEC §C2).
        private static List<(string Id, int Version, IOperation Op)> StandardOps()
        {
            var ops = new List<(string, int, IOperation)>();
            foreach (var type in typeof(OpenSceneOperation).Assembly.GetTypes())
            {
                var identity = OperationEligibility.DeclaredIdentityOf(type);
                if (identity is null || type.IsAbstract)
                {
                    continue;
                }
                var op = (IOperation)Activator.CreateInstance(type)!;
                ops.Add((identity.Id, identity.Version, op));
            }
            return ops;
        }

        [Test]
        public void EveryStandardOperationIsCoveredOrExplicitlyExcluded()
        {
            var manifest = Manifest();
            var covered = manifest["operations"]!
                .Select(o => (string)o["id"]!).ToList();
            var excluded = manifest["excluded"]!
                .Select(o => (string)o["id"]!).ToList();
            var declared = covered.Concat(excluded).ToList();

            var duplicates = declared
                .GroupBy(id => id).Where(g => g.Count() > 1)
                .Select(g => g.Key).ToList();
            Assert.IsEmpty(duplicates,
                "Operation ids covered twice: " + string.Join(", ", duplicates));

            var registry = StandardOps()
                .Select(x => x.Id).OrderBy(id => id).ToList();
            Assert.AreEqual(registry, declared.OrderBy(id => id).ToList(),
                "the manifest must name every shipped Operation exactly " +
                "once — covered or excluded");
        }

        [Test]
        public void CoveredOperationsMatchDescriptorPolicy()
        {
            var manifest = Manifest();
            var byId = StandardOps().ToDictionary(x => x.Id, x => x.Op);
            foreach (var entry in manifest["operations"]!
                    .Concat(manifest["excluded"]!))
            {
                var id = (string)entry["id"]!;
                var op = byId[id];
                Assert.AreEqual(
                    op.Descriptor.Idempotency.ToString().ToLowerInvariant(),
                    (string)entry["idempotency"]!,
                    id + ": manifest idempotency disagrees with the " +
                    "registered descriptor");
                Assert.AreEqual(
                    op.Descriptor.ExecutionMode.ToString().ToLowerInvariant(),
                    (string)entry["executionMode"]!,
                    id + ": manifest executionMode disagrees with the " +
                    "registered descriptor");
            }
        }

        [Test]
        public void CellVerdictsUseDeclaredVocabularyAndFitThePolicy()
        {
            var manifest = Manifest();
            var verdicts = manifest["verdicts"]!
                .ToObject<Dictionary<string, string>>()!.Keys;
            var faultPoints = manifest["faultPoints"]!
                .ToObject<Dictionary<string, string>>()!.Keys;
            var restartModes = manifest["restartModes"]!
                .ToObject<Dictionary<string, string>>()!.Keys;

            foreach (var entry in manifest["operations"]!)
            {
                var id = (string)entry["id"]!;
                var idempotent =
                    (string)entry["idempotency"]! == "idempotent";
                var cells = (JObject)entry["cells"]!;
                foreach (var cell in cells.Properties())
                {
                    Assert.IsTrue(faultPoints.Contains(cell.Name),
                        id + ": undeclared fault point " + cell.Name);
                    var modes = cell.Value.Type == JTokenType.String
                        ? null
                        : (JObject)cell.Value;
                    if (cell.Value.Type == JTokenType.String)
                    {
                        Assert.Fail(id + ": cell " + cell.Name +
                            " must key by restart mode, not a bare verdict");
                    }
                    foreach (var mode in modes!.Properties())
                    {
                        Assert.IsTrue(restartModes.Contains(mode.Name),
                            id + ": cell " + cell.Name +
                            " uses undeclared restart mode " + mode.Name);
                        var verdict = mode.Value.Type == JTokenType.String
                            ? (string)mode.Value!
                            : (string)mode.Value["v"]!;
                        Assert.IsTrue(verdicts.Contains(verdict),
                            id + ": cell " + cell.Name + "/" + mode.Name +
                            " uses undeclared verdict " + verdict);
                        if (idempotent)
                        {
                            Assert.AreNotEqual("adopted", verdict,
                                id + " is Idempotent — no Reconcile can " +
                                "adopt its cells");
                            Assert.AreNotEqual("needs-review", verdict,
                                id + " is Idempotent — its durable-tail " +
                                "rows re-execute, never review");
                        }
                    }
                }
            }
        }

        // Does a harness's TestCaseSource produce a row for exactly this
        // manifest cell? The sources carry (key, fault, sameSession) —
        // the coverage the check derives is the members' own content, so
        // a dropped or re-scoped row is a dropped cell here.
        private static bool SourceCovers(
            IEnumerable<TestCaseData> rows,
            string key, string fault, string mode) =>
            rows.Any(d =>
                (string)d.Arguments[0]! == key &&
                (string)d.Arguments[1]! == fault &&
                ((bool)d.Arguments[2]! ? "same-session" : "new-session") ==
                    mode);

        // A named [UnityTest] row exists on the reload suite — nameof
        // ties the coverage claim to the real member: a rename fails
        // compile, a removal fails this check.
        private static bool ReloadRowExists(string method) =>
            typeof(GitPackageInterruptionReloadTests).GetMethod(
                method,
                BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic) is { } info &&
            info.GetCustomAttributes(true).Any(
                a => a.GetType().Name == "UnityTestAttribute");

        // Does the named harness contain a row that exercises exactly
        // this (key, fault point, restart mode) cell? The manifest may
        // only claim coverage a test method actually produces — the
        // coverage below is derived from each harness's own
        // TestCaseSource members where they exist; the cell fan-out one
        // row legitimately covers (a real reload row's cut+applied-world
        // tail, asset.import's waiting tail, the §F5 case rows) is
        // spelled out beside it.
        private static bool HarnessCovers(
            string harness, string manifestId, string fault, string mode)
        {
            var key = AtF07Matrix.MatrixKey(manifestId);
            switch (harness)
            {
                case "GenericFaultPointTests":
                    // The generic boundary rows' own TestCaseSources —
                    // IdempotentKeys x the three fault points x both
                    // in-domain modes.
                    return SourceCovers(
                        GenericFaultPointTests.PreflightRows()
                            .Concat(GenericFaultPointTests.JournalAppendRows())
                            .Concat(GenericFaultPointTests.CacheWriteRows()),
                        key, fault, mode);
                case "FaultInjectionMatrixTests":
                    // The cut-tail boundary rows' own TestCaseSources —
                    // IdempotentKeys minus asset.import x the three cut
                    // faults x both in-domain modes.
                    if (SourceCovers(
                            FaultInjectionMatrixTests.PreMutationRows()
                                .Concat(FaultInjectionMatrixTests
                                    .PostMutationRows())
                                .Concat(FaultInjectionMatrixTests
                                    .OutcomePublishRows()),
                            key, fault, mode))
                    {
                        return true;
                    }
                    // asset.import's dedicated rows: the started tail
                    // proves pre-mutation; the intact parked waiting
                    // tail is one injection covering the mid-request
                    // cells (post-mutation, outcome-publish) and the
                    // same-session domain-reload cell — the modes are
                    // the rows' own TestCaseSources.
                    if (key != "asset.import" || mode == "process")
                    {
                        return false;
                    }
                    var waitingModes =
                        FaultInjectionMatrixTests.AssetImportWaitingRows()
                            .Select(d => (bool)d.Arguments[0]!
                                ? "same-session" : "new-session")
                            .ToList();
                    var startedModes =
                        FaultInjectionMatrixTests.AssetImportStartedRows()
                            .Select(d => (bool)d.Arguments[0]!
                                ? "same-session" : "new-session")
                            .ToList();
                    return fault switch
                    {
                        "pre-mutation" => startedModes.Contains(mode),
                        "post-mutation" or "outcome-publish" =>
                            waitingModes.Contains(mode),
                        "domain-reload" =>
                            mode == "same-session" &&
                                waitingModes.Contains(mode),
                        _ => false,
                    };
                case "FaultInjectionRestartTests":
                    // The logical name for
                    // AtF07RestartMatrixTests.FaultMatrix_RealProcessRestart
                    // — FaultsFor(key) is the process cells the
                    // arrange-fault/verify-fault children drive.
                    return mode == "process" &&
                        AtF07RestartMatrixTests.FaultsFor(key)
                            .Contains(fault);
                case "AtF07ReconcilableMatrixTests":
                    if (!AtF07Matrix.OpKeys.Contains(key))
                    {
                        return false;
                    }
                    // The generic boundary rows' own TestCaseSources.
                    if (SourceCovers(
                            AtF07ReconcilableMatrixTests
                                .GenericPreflightRows()
                                .Concat(AtF07ReconcilableMatrixTests
                                    .GenericJournalAppendRows())
                                .Concat(AtF07ReconcilableMatrixTests
                                    .GenericCacheWriteRows()),
                            key, fault, mode))
                    {
                        return true;
                    }
                    if (mode == "new-session")
                    {
                        // §F5 cases 1-2: the cut-tail boundary verdicts.
                        return fault is "pre-mutation" or "post-mutation" or
                            "outcome-publish";
                    }
                    // same-session: the domain-reload row injects the
                    // identical cut+applied-world tail — the same cell
                    // for post-mutation and outcome-publish.
                    return mode == "same-session" &&
                        AtF07ReconcilableMatrixTests.DomainReloadOps
                            .Contains(key) &&
                        fault is "domain-reload" or "post-mutation" or
                            "outcome-publish";
                case "AtF07RestartMatrixTests":
                    // SPEC §F5 case 6: a real Editor restart over a cut
                    // tail in the applied world — every OpKeys member at
                    // the process boundary's cut-tail cells.
                    return mode == "process" &&
                        AtF07Matrix.OpKeys.Contains(key) &&
                        fault is "post-mutation" or "outcome-publish" or
                            "process-kill";
                case "GitPackageInterruptionReloadTests":
                    // The real reload suite is package.add's Git leg —
                    // the persisted-token waiting-tail row (the
                    // mid-request post-mutation cell) and the
                    // broken-tail row (the domain-reload boundary).
                    return mode == "same-session" && key == "package.add" &&
                        ((fault == "post-mutation" && ReloadRowExists(
                            nameof(GitPackageInterruptionReloadTests
                                .StepWaiting_PersistedToken_ResumesAcrossReload))) ||
                         (fault == "domain-reload" && ReloadRowExists(
                            nameof(GitPackageInterruptionReloadTests
                                .MidWaiting_BrokenTail_ResumesAcrossReload))));
                case "FaultInjectionCoreMatrixTests":
                    // The FileRunStore journal/cache mechanics — an
                    // op-agnostic harness: any cell that credits it is
                    // honestly covered.
                    return true;
                default:
                    return false;
            }
        }

        private static void AssertUniqueRowNames(
            string harness, IEnumerable<TestCaseData> rows)
        {
            var names = rows.Select(d => d.TestName ?? string.Empty).ToList();
            Assert.IsTrue(names.All(n => n.Length != 0),
                harness + ": every fault-matrix row must have an explicit name");
            var duplicates = names.GroupBy(n => n)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key + " x" + g.Count())
                .ToList();
            Assert.IsEmpty(duplicates,
                harness + " duplicate fault-matrix row names: " +
                string.Join(", ", duplicates));
        }

        [Test]
        public void FaultMatrixRowDisplayNamesAreUniqueWithinEachHarness()
        {
            AssertUniqueRowNames(
                nameof(AtF07ReconcilableMatrixTests),
                AtF07ReconcilableMatrixTests.GenericPreflightRows()
                    .Concat(AtF07ReconcilableMatrixTests
                        .GenericJournalAppendRows())
                    .Concat(AtF07ReconcilableMatrixTests.GenericCacheWriteRows()));
            AssertUniqueRowNames(
                nameof(FaultInjectionMatrixTests),
                FaultInjectionMatrixTests.PreMutationRows()
                    .Concat(FaultInjectionMatrixTests.PostMutationRows())
                    .Concat(FaultInjectionMatrixTests.OutcomePublishRows())
                    .Concat(FaultInjectionMatrixTests.AssetImportWaitingRows())
                    .Concat(FaultInjectionMatrixTests.AssetImportStartedRows()));
            AssertUniqueRowNames(
                nameof(GenericFaultPointTests),
                GenericFaultPointTests.PreflightRows()
                    .Concat(GenericFaultPointTests.JournalAppendRows())
                    .Concat(GenericFaultPointTests.CacheWriteRows()));
        }

        [Test]
        public void EveryCoveredCellNamesARealHarnessClass()
        {
            var manifest = Manifest();
            var harnesses = manifest["harnesses"]!
                .ToObject<Dictionary<string, string>>()!;
            var own = typeof(FaultInjectionManifestConsistencyTests)
                .Assembly.GetTypes().Select(t => t.Name).ToHashSet();

            foreach (var entry in manifest["operations"]!)
            {
                var id = (string)entry["id"]!;
                foreach (var cell in ((JObject)entry["cells"]!).Properties())
                {
                    foreach (var mode in ((JObject)cell.Value).Properties())
                    {
                        if (mode.Value.Type != JTokenType.Object)
                        {
                            continue;
                        }
                        var node = (JObject)mode.Value;
                        var status = (string?)node["s"] ?? "executed";
                        var harness = (string?)node["h"];
                        if (status == "executed")
                        {
                            Assert.IsNotNull(harness,
                                id + "/" + cell.Name + "/" + mode.Name +
                                ": an executed cell must name its harness");
                            Assert.IsTrue(
                                harnesses.ContainsKey(harness!) ||
                                    own.Contains(harness!),
                                id + "/" + cell.Name + "/" + mode.Name +
                                " names unknown harness " + harness);
                            Assert.IsTrue(
                                HarnessCovers(
                                    harness!, id, cell.Name, mode.Name),
                                id + "/" + cell.Name + "/" + mode.Name +
                                ": " + harness + " has no row covering " +
                                "this cell (key " +
                                AtF07Matrix.MatrixKey(id) + ", fault " +
                                cell.Name + ")");
                        }
                        else
                        {
                            Assert.IsNull(harness,
                                id + "/" + cell.Name + "/" + mode.Name +
                                ": a " + status +
                                " cell must not claim a harness");
                        }
                    }
                }
            }
        }
    }
}
