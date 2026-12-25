#nullable enable

// The linked Run that a real domain reload (ResumeBranchingReloadTests) and a
// real process kill (AtF07InterruptionTests) interrupt inside its second child
// (SPEC §D9, AT-F09; local:T-W4.6-16:linked-recovery).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// Two saved children, chained. Steps: <c>start</c>, <c>one/write</c>,
    /// <c>two/write</c>, <c>two/hold</c>, <c>after</c>. Every write appends its
    /// input texts as one line to <c>effects.txt</c>, so a repeated step, an
    /// edited child and a wrong default each change that file. A Run lives in one
    /// directory with its Run Store in <c>store</c>.
    /// </summary>
    internal static class LinkedRunFixture
    {
        private const string WriteOp = "test.linked.write";
        private const string HoldOp = "test.linked.hold";

        internal const int ChildWriteStep = 2;
        internal const string ChildWriteLine = "parent+child";
        internal const string AllEffects = "parent\nparent+child\nparent+child+parent\n";

        // The journal as "type step state code", in order.
        private const string UntilChildWriteStarted =
            "run_accepted; run_started; step_started 0; step_succeeded 0; " +
            "step_started 1; step_succeeded 1; step_started 2; ";
        private const string AfterChildWrite =
            "step_started 3; step_waiting 3; step_succeeded 3; " +
            "step_started 4; step_succeeded 4; run_finished succeeded";
        internal const string Adopted = UntilChildWriteStarted +
            "run_resumed; step_succeeded 2 reconciled; " + AfterChildWrite;
        internal const string RunAgain = UntilChildWriteStarted +
            "run_resumed; step_started 2; step_succeeded 2; " + AfterChildWrite;
        internal const string LeftForReview = UntilChildWriteStarted +
            "step_needs_review 2 OW-RUN-011";
        internal const string WaitContinued = UntilChildWriteStarted +
            "step_succeeded 2; step_started 3; step_waiting 3; run_resumed; " +
            "step_succeeded 3; step_started 4; step_succeeded 4; run_finished succeeded";

        internal static string StoreOf(string directory) => Path.Combine(directory, "store");
        internal static string EffectsFile(string directory) =>
            Path.Combine(directory, "effects.txt");
        internal static string GateFile(string directory) =>
            Path.Combine(directory, "gate.release");

        // ── The saved workflows ─────────────────────────────────────────────────

        internal static void WriteChildren(string projectRoot, string folder)
        {
            Directory.CreateDirectory(Path.Combine(projectRoot, folder));
            File.WriteAllText(Path.Combine(projectRoot, folder, "First.opweave.json"), Strict(@"{
                'schemaVersion': '1.0', 'id': 'example.linked-first',
                'inputs': [{'id': 'text', 'type': 'core.String', 'required': true}],
                'outputs': [{'id': 'line', 'from': {'node': 'write', 'port': 'line'}}],
                'nodes': [
                    {'id': 'start', 'operation': 'core.start', 'version': 1},
                    {'id': 'write', 'operation': 'test.linked.write', 'version': 1}],
                'controlEdges': [{'from': 'start', 'to': 'write'}],
                'inputBindings': [
                    {'fromInput': 'text', 'to': {'node': 'write', 'port': 'text'}}]}"));
            WriteSecondChild(projectRoot, folder, "child");
        }

        /// <summary>Deletes the first child and gives the second another default.</summary>
        internal static void ChangeChildren(string projectRoot, string folder)
        {
            File.Delete(Path.Combine(projectRoot, folder, "First.opweave.json"));
            WriteSecondChild(projectRoot, folder, "edited");
        }

        private static void WriteSecondChild(
            string projectRoot, string folder, string defaultText) =>
            File.WriteAllText(Path.Combine(projectRoot, folder, "Second.opweave.json"), Strict(@"{
                'schemaVersion': '1.0', 'id': 'example.linked-second',
                'inputs': [
                    {'id': 'previous', 'type': 'core.String', 'required': true},
                    {'id': 'text', 'type': 'core.String', 'required': false,
                        'default': '" + defaultText + @"'}],
                'outputs': [{'id': 'line', 'from': {'node': 'write', 'port': 'line'}}],
                'nodes': [
                    {'id': 'start', 'operation': 'core.start', 'version': 1},
                    {'id': 'write', 'operation': 'test.linked.write', 'version': 1},
                    {'id': 'hold', 'operation': 'test.linked.hold', 'version': 1}],
                'controlEdges': [
                    {'from': 'start', 'to': 'write'}, {'from': 'write', 'to': 'hold'}],
                'inputBindings': [
                    {'fromInput': 'previous', 'to': {'node': 'write', 'port': 'previous'}},
                    {'fromInput': 'text', 'to': {'node': 'write', 'port': 'text'}}]}"));

        private static string Strict(string json) => JObject.Parse(json).ToString();

        /// <summary>Validates the parent against the children as saved now.</summary>
        internal static (WorkflowDocument Parent, ValidationReport Report) Validate(
            RunnerHostFixture fixture, string folder)
        {
            var parent = WorkflowSerializer.Read(Strict(@"{
                'schemaVersion': '1.0', 'id': 'example.linked-parent',
                'inputs': [{'id': 'text', 'type': 'core.String', 'required': false,
                    'default': 'parent'}],
                'nodes': [
                    {'id': 'start', 'operation': 'core.start', 'version': 1},
                    {'id': 'one', 'operation': 'core.subworkflow', 'version': 1,
                        'parameters': {'workflowPath': '" + folder + @"/First.opweave.json'}},
                    {'id': 'two', 'operation': 'core.subworkflow', 'version': 1,
                        'parameters': {'workflowPath': '" + folder + @"/Second.opweave.json'}},
                    {'id': 'after', 'operation': 'test.linked.write', 'version': 1}],
                'controlEdges': [
                    {'from': 'start', 'to': 'one'}, {'from': 'one', 'to': 'two'},
                    {'from': 'two', 'to': 'after'}],
                'dataEdges': [
                    {'from': {'node': 'one', 'port': 'line'},
                        'to': {'node': 'two', 'port': 'previous'}},
                    {'from': {'node': 'two', 'port': 'line'},
                        'to': {'node': 'after', 'port': 'previous'}}],
                'inputBindings': [
                    {'fromInput': 'text', 'to': {'node': 'one', 'port': 'text'}},
                    {'fromInput': 'text', 'to': {'node': 'after', 'port': 'text'}}]}")).Value!;
            var report = UnityWorkflowCompiler.Create(
                    fixture.Snapshot(),
                    new UnityTypeProbe(),
                    UnityPlanProvenance.Capture(IntegrityLevel.Weak, new[]
                    {
                        new TypeProviderCandidate(
                            CoreTypeProvider.ProviderId, new CoreTypeProvider(),
                            OperationOrigin.Standard),
                        new TypeProviderCandidate(
                            UnityTypeProvider.ProviderId, new UnityTypeProvider(),
                            OperationOrigin.Standard),
                    }),
                    childWorkflows: new ProjectChildWorkflows(RunnerHostFixture.ProjectRoot))
                .Validate(new ValidationRequest(
                    parent, null, ValidationMode.Static, ActorKind.Agent));
            return (parent, report);
        }

        internal static (WorkflowDocument Parent, CompiledPlan Plan) Compile(
            RunnerHostFixture fixture, string folder)
        {
            var (parent, report) = Validate(fixture, folder);
            return (parent, report.Plan ?? throw new InvalidOperationException(
                "the linked workflow was refused: " +
                string.Join("; ", report.Errors.Select(d => d.Code + " " + d.Message))));
        }

        // ── The Run ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Every session of the Run registers the same Operations and compares the
        /// live environment. <paramref name="written"/> sees each line once it is
        /// on disk and before its step has a result.
        /// </summary>
        internal static void Register(
            RunnerHostFixture fixture, string directory, Action<string>? written = null)
        {
            fixture.CaptureEnvironment = UnityEnvironmentSnapshot.Capture;
            fixture.Register(new StartOperation(), '0');
            fixture.Register(new SubworkflowOperation(), '2');
            fixture.Register(new WriteOperation(EffectsFile(directory), written), '4');
            fixture.Register(
                new InterruptionScenarioEntry.FileGateWaitableOperation(
                    HoldOp, GateFile(directory)),
                '6');
        }

        /// <summary>
        /// Appends its input texts as one line. Preflight records the file, so
        /// Reconcile can prove both that the line was added and that it was not.
        /// </summary>
        private sealed class WriteOperation : IOperation
        {
            private readonly string _file;
            private readonly Action<string>? _written;

            internal WriteOperation(string file, Action<string>? written)
            {
                _file = file;
                _written = written;
            }

            public OperationDescriptor Descriptor { get; } = Op.Define(WriteOp, 1)
                .Summary("Appends its texts as one line of a file.")
                .Input("previous", "core.String", required: false)
                .Input("text", "core.String", required: true)
                .Output("line", "core.String")
                .Effects(EffectNames.AssetModify)
                .Idempotency(Idempotency.Reconcilable)
                .Build();

            private string Content => File.Exists(_file) ? File.ReadAllText(_file) : "";

            private static string Line(StepContext ctx) =>
                (ctx.IsPresent("previous") ? ctx.Get<string>("previous") + "+" : "") +
                ctx.Get<string>("text");

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) => new PreflightResult(
                Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                JsonValue.From(new JObject { ["before"] = Content }));

            public StepResult Execute(StepContext ctx)
            {
                var line = Line(ctx);
                File.AppendAllText(_file, line + "\n");
                _written?.Invoke(line);
                ctx.SetOutput("line", line);
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();

            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot)
            {
                var before = (string)snapshot.ToToken()["before"]!;
                var line = Line(ctx);
                if (Content == before)
                {
                    return new ReconcileResult.NotApplied();
                }
                return Content == before + line + "\n"
                    ? new ReconcileResult.Completed(new Dictionary<string, JsonValue>
                    {
                        ["line"] = JsonValue.From(new JValue(line)),
                    })
                    : (ReconcileResult)new ReconcileResult.Unknown("The file holds other content.");
            }

            public void Cancel(StepContext ctx)
            {
            }
        }

        // ── Raw evidence ────────────────────────────────────────────────────────

        private static string[] RunFiles(string runId) => new[]
        {
            "lock.json",
            Path.Combine("Runs", runId, "plan.json"),
            Path.Combine("Runs", runId, "journal.ndjson"),
        };

        /// <summary>Copies what the interruption left to <c>interrupted</c>.</summary>
        internal static void KeepInterrupted(string directory, string runId)
        {
            foreach (var file in RunFiles(runId))
            {
                var copy = Path.Combine(directory, "interrupted", file);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(Path.Combine(StoreOf(directory), file), copy);
            }
        }

        /// <summary>
        /// Copies the directory of a recovered Run to the artifact root that
        /// <c>run_unity_editmode.py</c> sets.
        /// </summary>
        internal static void KeepRecovered(string directory)
        {
            var artifacts = Environment.GetEnvironmentVariable("OPWEAVE_COMPAT67_ARTIFACT_ROOT");
            if (!string.IsNullOrEmpty(artifacts))
            {
                CopyDirectory(directory, Path.Combine(artifacts, Path.GetFileName(directory)));
            }
        }

        /// <summary>Checks the files of a Run whose recovery is over.</summary>
        internal static void AssertRecovered(
            string directory, string runId, string journal, string effects)
        {
            var row = Path.GetFileName(directory);
            var store = StoreOf(directory);
            string Before(int file) =>
                File.ReadAllText(Path.Combine(directory, "interrupted", RunFiles(runId)[file]));
            string After(int file) =>
                File.ReadAllText(Path.Combine(store, RunFiles(runId)[file]));

            Assert.AreEqual(journal, Story(store, runId), row);
            Assert.AreEqual(effects, File.ReadAllText(EffectsFile(directory)), row);
            Assert.AreEqual(Before(1), After(1), row + ": the stored Plan");
            StringAssert.StartsWith(Before(2), After(2), row + ": the journal is append-only");
            StringAssert.Contains("\"runId\":\"" + runId + "\"", Before(0), row);
            StringAssert.DoesNotContain("\"frame\"", After(2), row);
            StringAssert.DoesNotContain("\"iteration\"", After(2), row);
            Assert.AreEqual(
                new[] { runId },
                Directory.GetDirectories(Path.Combine(store, "Runs")).Select(Path.GetFileName),
                row);
            Assert.AreEqual(
                new[] { runId },
                JObject.Parse(File.ReadAllText(Path.Combine(store, "index.json")))["runs"]!
                    .Select(run => (string?)run["runId"]),
                row);
            if (journal.EndsWith("run_finished succeeded", StringComparison.Ordinal))
            {
                Assert.AreEqual("", After(0), row + ": the Run lock is given back");
            }
        }

        private static string Story(string store, string runId) => string.Join("; ",
            RunnerHostFixture.JournalLines(store, runId).Skip(1)
                .Select(line => JObject.Parse(line))
                .Where(record => (string?)record["type"] is not ("log" or "step_progress"))
                .Select(record => string.Join(" ", new[]
                {
                    (string?)record["type"],
                    (string?)record["step"],
                    (string?)record["data"]?["state"],
                    (string?)record["data"]?["error"],
                    (bool?)record["data"]?["reconciled"] == true ? "reconciled" : null,
                }.Where(part => part is not null))));

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            }
            foreach (var child in Directory.GetDirectories(source))
            {
                CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
            }
        }
    }
}
