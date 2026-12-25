#nullable enable

// T-W5.1-06 [Edit] tests (SPEC §H9 仕様 10, §H4 item 4, §D8, §E8): the
// legacy lane's execution actions over the real OpWeaveRunnerHost —
// shared acceptance, approval → execution → completion, decline → no
// Run + OW-PERM-003, invalid refusal before acceptance, journaled
// cancel, the pre-execution sync gate, fixed result text and the
// open-Run-Viewer seam. The windows are detached file-backed windows;
// no modal or graphics device is required because every presentation
// seam is scripted.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.DocumentServices;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using OpWeave.UnityAdapter.Tests;
using OpWeave.Viewer;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyExecutionActionsTests
    {
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        private string _projectRoot = null!;
        private string _dir = null!;
        private string _fixtureRoot = null!;
        private RunnerHostFixture _fixture = null!;
        private readonly List<LegacyWorkflowWindow> _windows =
            new List<LegacyWorkflowWindow>();
        private readonly List<string> _identities = new List<string>();
        private bool _confirmAnswer;
        private RunApprovalDetail? _confirmDetail;
        private int _confirmCalls;
        private int _runViewerOpens;
        private int _promptCount;

        [SetUp]
        public void SetUp()
        {
            _projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _dir = Path.GetFullPath(Path.Combine(
                _projectRoot, "Temp", "OpWeaveLegacyExecutionTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            _fixtureRoot = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "LegacyExecutionActionsTests",
                "t" + Guid.NewGuid().ToString("N"));
            _fixture = new RunnerHostFixture(_fixtureRoot);

            var start = new StartOperation();
            _fixture.Operations.Add(new RegisteredOperation(
                start.Descriptor, OperationOrigin.Standard, "OpWeave.Operations",
                null, new string('a', 64), new string('b', 64))
            {
                Implementation = start,
            });
            _fixture.Register(new ImmediateOperation("test.legacy.mark"), 'c');
            _fixture.Register(new ImmediateOperation("test.legacy.diskmark"), 'd');
            _fixture.Register(new ImmediateOperation("test.legacy.lanemark"), 'a');
            _fixture.Register(new AskDeleteOperation(), 'e');
            _fixture.Register(new AskCodeOperation(), 'b');
            _fixture.Register(new PlannedChangeOperation(), 'c');
            _fixture.Register(new RunnerHostFixture.LabelWaitableOperation(
                "test.legacy.wait"), 'd');
            _fixture.Register(new UndoSideEffectOperation(), '0');
            DestroyUndoSideEffectFixture();

            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            LegacyExecutionActions.ResetExecutionTestState();
            LegacyEditorCommands.WindowPresenter = _ => { };
            LegacyJsonSync.RegistrySnapshotSource = () => _fixture.Snapshot();
            LegacyLiveValidation.PolicyEnvironment =
                () => _fixture.Host.CurrentRunPolicyEnvironment();
            LegacyExecutionActions.RunnerHost = () => _fixture.Host;
            _confirmAnswer = true;
            _confirmDetail = null;
            _confirmCalls = 0;
            LegacyExecutionActions.ConfirmAskEffects = detail =>
            {
                _confirmCalls++;
                _confirmDetail = detail;
                return _confirmAnswer;
            };
            _runViewerOpens = 0;
            LegacyExecutionActions.OpenRunViewerCommand = () => _runViewerOpens++;
            _promptCount = 0;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var window in _windows)
            {
                if (window != null)
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
            }
            _windows.Clear();
            DestroyUndoSideEffectFixture();
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            LegacyExecutionActions.ResetExecutionTestState();
            ClearIntentRecords();
            _fixture.Dispose();
            if (Directory.Exists(_fixtureRoot))
            {
                Directory.Delete(_fixtureRoot, true);
            }
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        // ── Validate / Dry Run ───────────────────────────────────────

        [Test]
        public void Validate_ValidWorkflow_Passes_AndPublishesNoErrors()
        {
            var window = OpenWorkflow("validate.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));

            var result = window.ValidateCommand();

            Assert.IsTrue(result.Ok, Describe(result));
            Assert.AreEqual("Validation passed.", result.Message);
            Assert.AreEqual("Validation passed.", window.ExecutionStatus);
            Assert.IsFalse(result.Diagnostics.Any(d => d.Severity == Severity.Error));
        }

        [Test]
        public void DryRun_ReportsPlannedChanges_WithoutExecuting()
        {
            var operation = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<PlannedChangeOperation>()
                .Single();
            var window = OpenWorkflow("dryrun.opweave.json",
                WorkflowDoc("nPlanned", "test.legacy.plan"));

            var result = window.DryRunCommand();

            Assert.IsTrue(result.Ok, Describe(result));
            StringAssert.Contains("1 planned change(s)", result.Message);
            StringAssert.Contains("guarantee: none", result.Message);
            Assert.Greater(operation.PreflightCalls, 0, "the dry run must drive Preflight");
            Assert.AreEqual(0, operation.ExecuteCalls,
                "a dry run never executes the Operation");
        }

        // ── Run / approval / execution / StepState ───────────────────

        [Test]
        public void Run_NoAsks_AcceptsWithoutConfirmation_AndExecutesToCompletion()
        {
            var operation = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<ImmediateOperation>()
                .Single(o => o.Descriptor.Id == "test.legacy.mark");
            var window = OpenWorkflow("run-noask.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));
            window.BuildView();
            var workflowFullPath = LegacyEditorCommands.FullPathOf(
                StoredPath("run-noask.opweave.json"));
            var beforeBytes = File.ReadAllBytes(workflowFullPath);
            var beforeWriteTime = File.GetLastWriteTimeUtc(workflowFullPath);
            _confirmAnswer = false;

            var result = window.RunCommand();

            Assert.AreEqual(0, _confirmCalls,
                "a Plan without asks must never reach the confirmation panel");
            Assert.IsTrue(result.Ok, Describe(result));
            Assert.IsNotNull(result.RunId);
            Assert.AreEqual(result.RunId, window.ExecutionDisplay.RunId,
                "the accepted Run attaches the window display");
            Assert.AreEqual(
                RunState.Queued, _fixture.Host.Coordinator.StateOf(result.RunId!));

            RunUntilTerminal(result.RunId!);
            Assert.AreEqual(
                RunState.Succeeded, _fixture.Host.Coordinator.StateOf(result.RunId!));
            Assert.AreEqual(1, operation.ExecuteCalls);
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["work"],
                "the final per-node StepState remains visible");
            Assert.AreEqual(StepState.Succeeded,
                window.View!.StepStateFor("work"),
                "the real Run event reached the node projection through the window");
            Assert.AreEqual("step: Succeeded", window.View.StepStateTextFor("work"));
            window.RebuildView();
            Assert.AreEqual("step: Succeeded", window.View.StepStateTextFor("work"),
                "the node-visible state survives a projection rebuild");
            Assert.IsNull(window.ExecutionDisplay.RunId,
                "the terminal Run unsubscribes while retaining final state");
            Assert.IsFalse(window.hasUnsavedChanges,
                "execution status and StepState presentation must never dirty the document");
            CollectionAssert.AreEqual(beforeBytes, File.ReadAllBytes(workflowFullPath),
                "StepState publication must never rewrite workflow bytes");
            Assert.AreEqual(beforeWriteTime, File.GetLastWriteTimeUtc(workflowFullPath),
                "StepState publication must never touch the workflow file timestamp");
        }

        [Test]
        public void Run_WithAsks_ApproveOnce_AllAsksListed_ApprovalIsJournaled_AndRuns()
        {
            var askDelete = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<AskDeleteOperation>()
                .Single();
            var askCode = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<AskCodeOperation>()
                .Single();
            var window = OpenWorkflow("run-ask.opweave.json", TwoAskWorkflowDoc());
            window.BuildView();
            _confirmAnswer = true;

            var result = window.RunCommand();

            Assert.AreEqual(1, _confirmCalls,
                "the pre-start confirmation must be asked exactly once");
            var detail = _confirmDetail!;
            Assert.AreEqual("", detail.RunId,
                "the panel decides before any Run exists");
            Assert.AreEqual(2, detail.Nodes.Count,
                "every simultaneous ask node must be listed together");
            var deleteDetail = detail.Nodes.Single(n => n.NodeId == "nAskDelete");
            Assert.AreEqual("test.legacy.ask", deleteDetail.OperationId);
            Assert.AreEqual(1, deleteDetail.Version);
            CollectionAssert.Contains(
                deleteDetail.ApprovalEffects.ToList(), EffectNames.AssetDelete);
            CollectionAssert.Contains(
                deleteDetail.Effects.ToList(), EffectNames.AssetDelete);
            Assert.AreEqual("Assets/Temp/legacy-ask.txt",
                (string?)deleteDetail.ConstantInputs["path"].ToToken(),
                "the confirmation detail carries the literal path value verbatim");

            var codeDetail = detail.Nodes.Single(n => n.NodeId == "nAskCode");
            Assert.AreEqual("test.legacy.askcode", codeDetail.OperationId);
            Assert.AreEqual(1, codeDetail.Version);
            CollectionAssert.Contains(
                codeDetail.ApprovalEffects.ToList(), EffectNames.CodeWrite);
            CollectionAssert.Contains(
                codeDetail.Effects.ToList(), EffectNames.CodeWrite);
            Assert.AreEqual("Assets/Temp/legacy-code.txt",
                (string?)codeDetail.ConstantInputs["path"].ToToken(),
                "the second ask node's literal path is shown alongside the first");
            Assert.AreEqual("input:approvalNote", codeDetail.BoundInputs["note"],
                "a workflow-input-bound port is rendered as its binding, not as a literal");
            Assert.IsFalse(codeDetail.ResolvedInputs["note"].IsPresent,
                "the legacy surface supplies no execution input value for the bound port");
            Assert.IsNull(codeDetail.ResolvedInputs["note"].Value);

            foreach (var nodeId in new[] { "nAskDelete", "nAskCode" })
            {
                Assert.IsTrue(detail.UsedOperations.Any(u =>
                    u.NodeId == nodeId &&
                    u.Origin == OperationOrigin.Custom &&
                    u.AssemblyName == "Example.Operations"),
                    "the confirmation detail identifies the custom operation source for " + nodeId);
            }
            Assert.IsNotEmpty(detail.PlanHash,
                "the confirmation is bound to the compiled planHash");
            Assert.IsTrue(result.Ok, Describe(result));
            var runId = result.RunId!;
            Assert.AreEqual(RunState.Queued, _fixture.Host.Coordinator.StateOf(runId),
                "the approved Run must leave AwaitingApproval");
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(_fixtureRoot, runId, "approval_granted"),
                "approval must land on the human-only journaled path");
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(_fixtureRoot, runId, detail.PlanHash),
                "the journaled approval is bound to the same compiled planHash");

            RunUntilTerminal(runId);
            Assert.AreEqual(RunState.Succeeded,
                _fixture.Host.Coordinator.StateOf(runId));
            Assert.AreEqual(1, askDelete.ExecuteCalls);
            Assert.AreEqual(1, askCode.ExecuteCalls);
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["nAskDelete"]);
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["nAskCode"]);
            Assert.AreEqual("step: Succeeded", window.View!.StepStateTextFor("nAskDelete"),
                "the approved real Run paints the first ask node's StepState after completion");
            Assert.AreEqual("step: Succeeded", window.View!.StepStateTextFor("nAskCode"),
                "the approved real Run paints the second ask node's StepState after completion");
        }

        [Test]
        public void UndoAfterCompletedApprovedRun_LeavesRunStoreAndExecutionStateUntouched()
        {
            // T-W5.1-10 boundary proof over the real host fixture: document
            // Undo is not UnityEditor.Undo, a cancel, an approval mutation or
            // an Operation compensating action. After an approved Run has
            // completed, undoing a later document edit restores only the
            // in-memory document and leaves the journaled Run store,
            // confirmation count, execution counter and StepState display as
            // they were.
            var askDelete = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<AskDeleteOperation>()
                .Single();
            var window = OpenWorkflow("undo-after-run.opweave.json",
                UndoBoundaryWorkflowDoc());
            window.BuildView();
            _confirmAnswer = true;
            Assert.IsNull(GameObject.Find(UndoSideEffectOperation.ObjectName),
                "the controlled Unity side-effect fixture starts absent");

            var result = window.RunCommand();
            Assert.IsTrue(result.Ok, Describe(result));
            var runId = result.RunId!;
            Assert.AreEqual(1, _confirmCalls,
                "the fixture Run crosses the human approval path once");
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(_fixtureRoot, runId, "approval_granted"),
                "the approval is journaled before Undo is exercised");
            RunUntilTerminal(runId);
            Assert.AreEqual(RunState.Succeeded,
                _fixture.Host.Coordinator.StateOf(runId));
            Assert.AreEqual(1, askDelete.ExecuteCalls);
            Assert.IsNotNull(GameObject.Find(UndoSideEffectOperation.ObjectName),
                "the completed Operation produced its controlled Unity scene side effect");
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["nAsk"]);
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["nSideEffect"]);
            var documentAfterRun = window.Document!;
            var workflowPath = LegacyEditorCommands.FullPathOf(
                StoredPath("undo-after-run.opweave.json"));
            var workflowBytes = File.ReadAllBytes(workflowPath);
            var storeBefore = StoreFingerprint(_fixtureRoot);

            var edit = window.SetParameterEdit(
                "nAsk", "path", new JValue("Assets/Temp/undo-does-not-revert.txt"));
            Assert.IsTrue(edit.Applied,
                "the post-Run document edit must apply before Undo");
            Assert.AreEqual(1, window.UndoHistoryCount);
            LegacyUndoRedoTests.SendWindowKey(window, KeyCode.Z);

            Assert.AreSame(documentAfterRun, window.Document,
                "the window shortcut restores the exact immutable document state before the edit");
            Assert.IsFalse(window.hasUnsavedChanges,
                "restoring the baseline document is not itself a save or dirtying action");
            CollectionAssert.AreEqual(workflowBytes, File.ReadAllBytes(workflowPath),
                "Undo never writes the linked workflow file");
            CollectionAssert.AreEqual(storeBefore, StoreFingerprint(_fixtureRoot),
                "Undo must not append cancel/approval/journal records or mutate the Run store");
            Assert.AreEqual(RunState.Succeeded,
                _fixture.Host.Coordinator.StateOf(runId),
                "the completed Run state is unchanged");
            Assert.AreEqual(1, _confirmCalls,
                "Undo does not revisit or mutate approval");
            Assert.AreEqual(1, askDelete.ExecuteCalls,
                "Undo does not replay or compensate the executed Operation");
            Assert.IsNotNull(GameObject.Find(UndoSideEffectOperation.ObjectName),
                "Undo never reverts the completed Operation's Unity scene side effect");
            Assert.AreEqual(StepState.Succeeded,
                window.ExecutionDisplay.StepStates["nAsk"],
                "the retained terminal StepState is execution presentation, not document state");
            Assert.AreEqual(StepState.Succeeded,
                window.View!.StepStateFor("nAsk"),
                "the rebuilt projection keeps the execution display channel");
            Assert.IsNull(window.ExecutionDisplay.RunId,
                "the terminal Run stays detached; Undo neither cancels nor resurrects it");
        }

        [Test]
        public void Run_WithAsks_Decline_StartsNoRun_ReportsPerm003_AndAttachesNothing()
        {
            var window = OpenWorkflow("run-decline.opweave.json",
                WorkflowDoc("nAsk", "test.legacy.ask"));
            _confirmAnswer = false;

            var result = window.RunCommand();

            Assert.AreEqual(1, _confirmCalls);
            Assert.IsFalse(result.Ok, "a declined Run must not start");
            Assert.IsTrue(result.Diagnostics.Any(d => d.Code == "OW-PERM-003"),
                "the declined path surfaces the existing OW-PERM-003");
            var runs = _fixture.Host.Store.List(new RunQuery());
            Assert.IsTrue(runs.Ok);
            Assert.IsEmpty(runs.Value!, "declining must not persist any Run");
            Assert.IsNull(window.ExecutionDisplay.RunId,
                "a declined Run attaches no display");
        }

        [Test]
        public void Run_InvalidWorkflow_RefusesBeforeConfirmationOrAcceptance()
        {
            var window = OpenWorkflow("run-invalid.opweave.json",
                WorkflowDoc("work", "test.legacy.mark", connect: false));

            var result = window.RunCommand();

            Assert.IsFalse(result.Ok);
            Assert.AreEqual(0, _confirmCalls,
                "an invalid workflow never reaches the confirmation panel");
            var runs = _fixture.Host.Store.List(new RunQuery());
            Assert.IsTrue(runs.Ok);
            Assert.IsEmpty(runs.Value!,
                "an invalid workflow is refused before shared acceptance");
            Assert.IsTrue(result.Diagnostics.Any(d => d.Severity == Severity.Error));
        }

        // ── Cancel / Run Viewer / runner absence ─────────────────────

        [Test]
        public void Cancel_NoTrackedRun_Fails_RunningRun_IsJournaledCancelled()
        {
            var window = OpenWorkflow("cancel.opweave.json",
                WorkflowDoc("nWait", "test.legacy.wait"));
            window.BuildView();
            var none = window.CancelCommand();
            Assert.IsFalse(none.Ok, "Cancel without a tracked Run must refuse");
            Assert.AreEqual("Cancel: this workflow tracks no Run.", none.Message);

            var run = window.RunCommand();
            Assert.IsTrue(run.Ok, Describe(run));
            var runId = run.RunId!;
            RunTicks(4);

            var cancelled = window.CancelCommand();
            Assert.IsTrue(cancelled.Ok, cancelled.Message + " / " + Describe(cancelled));
            Assert.AreEqual(runId, cancelled.RunId);
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(_fixtureRoot, runId, "cancel_requested"),
                "the GUI cancel must record the journaled request");
            RunUntilTerminal(runId);
            Assert.AreEqual(RunState.Cancelled,
                _fixture.Host.Coordinator.StateOf(runId));
            Assert.AreEqual(StepState.Cancelled,
                window.ExecutionDisplay.StepStates["nWait"],
                "the cancelled step's final §E8 state remains visible after detach");
            Assert.AreEqual("step: Cancelled", window.View!.StepStateTextFor("nWait"),
                "the cancelled step state reaches the node projection");
            Assert.IsNull(window.ExecutionDisplay.RunId);
        }

        [Test]
        public void RunnerHostAbsent_DistinguishesMissingHost_AndCancelKeepsTrackedRunId()
        {
            var window = OpenWorkflow("missing-host.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));
            LegacyExecutionActions.RunnerHost = () => null;

            var run = window.RunCommand();
            Assert.IsFalse(run.Ok);
            StringAssert.Contains("not installed", run.Message);

            // Arrange a tracked run id through the display itself, then prove
            // a temporary host absence does not clear it as a side effect.
            var events = new StubRunEvents();
            window.AttachExecutionDisplay(events, "run_tracked");
            var cancel = window.CancelCommand();
            Assert.IsFalse(cancel.Ok);
            StringAssert.Contains("not installed", cancel.Message);
            Assert.AreEqual("run_tracked", window.ExecutionDisplay.RunId,
                "host absence must not drop the tracked run id");
        }

        [Test]
        public void OpenRunViewer_InvokesConfiguredMenuCommandOnce()
        {
            var result = LegacyExecutionActions.OpenRunViewer();
            Assert.IsTrue(result.Ok);
            Assert.AreEqual("Run Viewer opened.", result.Message);
            Assert.AreEqual(1, _runViewerOpens);
        }

        // ── Owner-clarified Run Viewer rejection path ────────────────

        [Test]
        public void RunViewerReject_AwaitingApprovalRun_EndsCancelled()
        {
            // This is deliberately distinct from pre-start decline: an
            // Agent-accepted ask Plan legitimately waits in AwaitingApproval,
            // and the human rejects it through the actual §H5 Run Viewer
            // panel. The shared coordinator turns that rejection into the
            // journaled Cancelled end (SPEC §H4 item 3, §E1).
            var ask = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<AskDeleteOperation>()
                .Single();
            var document = WorkflowDoc("ask", "test.legacy.ask", withPathParameter: true);
            var compiled = LegacyLiveValidation.Compile(document, ValidationMode.Static);
            Assert.IsFalse(compiled.EnvironmentUnavailable);
            Assert.IsFalse(compiled.RegistryUnavailable);
            Assert.IsNotNull(compiled.Report, "the real legacy workflow shape must compile");
            Assert.IsTrue(compiled.Report!.Ok,
                "the rejection fixture must use a valid compiled plan: " +
                string.Join(";", compiled.Diagnostics.Select(d => d.Code)));
            var plan = compiled.Report.Plan!;
            Assert.IsNotEmpty(plan.Approvals,
                "the compiled legacy ask shape must carry the approval requirement");
            var accepted = _fixture.Host.AcceptRun(
                plan, compiled.Document!, ActorKind.Agent, RunnerHostFixture.Options());
            Assert.IsTrue(accepted.Ok, "accept failed: " + accepted.Diagnostics.Count);
            var runId = accepted.Value!.RunId;
            Assert.AreEqual(RunState.AwaitingApproval,
                _fixture.Host.Coordinator.StateOf(runId));

            var viewer = ScriptableObject.CreateInstance<RunViewerWindow>();
            try
            {
                viewer.BuildView();
                viewer.BindSource(new RunViewerSource(
                    _fixture.Host, _fixture.Root, _fixture.Clock));
                var reason = viewer.rootVisualElement.Q<TextField>(
                    RunViewerWindow.RejectReasonName);
                Assert.IsNotNull(reason, "the actual approval panel must expose the reason field");
                reason!.value = "legacy rejection evidence";

                viewer.OnRejectClicked();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(viewer);
            }

            Assert.AreEqual(RunState.Cancelled,
                _fixture.Host.Coordinator.StateOf(runId));
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    _fixtureRoot, runId,
                    "\"type\":\"approval_rejected\"",
                    "\"reason\":\"legacy rejection evidence\""),
                "the human rejection must be journaled");
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    _fixtureRoot, runId,
                    "\"type\":\"run_finished\"", "\"state\":\"cancelled\""),
                "the rejected Run must end Cancelled");
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(_fixtureRoot, runId, ErrorCodes.OW_PERM_003));
            Assert.AreEqual(0, ask.ExecuteCalls,
                "a rejected Plan never executes its ask Operation");
        }

        // ── SPEC §H9 pre-execution sync gate ─────────────────────────

        [Test]
        public void ValidateCommand_ExternalChangeCancel_AbortsExecution_AndNeverUsesFocusMemory()
        {
            var stored = StoredPath("sync-gate.opweave.json");
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.mark"));
            var window = OpenWindow(stored);
            window.PerformOpenCheck();
            WriteDocument(stored, WorkflowDoc(
                "work", "test.legacy.mark", x: 900));
            LegacyJsonSync.ConflictChoiceProvider = _ =>
            {
                _promptCount++;
                return DocumentSyncChoice.Cancel;
            };

            var first = window.ValidateCommand();
            Assert.IsFalse(first.Ok);
            Assert.AreEqual(
                "Validate cancelled: external changes were not resolved.", first.Message);
            Assert.AreEqual(first.Message, window.ExecutionStatus);
            Assert.AreEqual(1, _promptCount);

            // A focus/open check remembers a Cancel for the session. The
            // explicit execution gate must still ask again rather than
            // silently compile through that remembered cancellation.
            var second = window.ValidateCommand();
            Assert.IsFalse(second.Ok);
            Assert.AreEqual(2, _promptCount,
                "execution must not reuse the focus-session prompt memory");
        }

        [Test]
        public void Validate_InvalidDocument_PublishesNodeDiagnostics_ThenUnsavedRepairPasses()
        {
            var stored = StoredPath("validate-invalid.opweave.json");
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.mark", connect: false));
            var diskBytes = File.ReadAllBytes(LegacyEditorCommands.FullPathOf(stored));
            var window = OpenWindow(stored);
            window.BuildView();

            var invalid = window.ValidateCommand();

            Assert.IsFalse(invalid.Ok);
            Assert.IsTrue(invalid.Diagnostics.Any(d =>
                d.Severity == Severity.Error && d.NodeId == "work"),
                "the invalid document must produce a node-mapped diagnostic");
            Assert.IsTrue(window.View!.DiagnosticsFor("work").Count > 0,
                "the diagnostic must land on the node badge channel");

            var output = window.View.ElementFor("start")!.ControlPortFor("next");
            var input = window.View.ElementFor("work")!.ControlInput;
            window.View.ConnectRequested!(output, input, null);
            var repaired = window.ValidateCommand();

            Assert.IsTrue(repaired.Ok, Describe(repaired) +
                " — validation must compile the repaired in-memory document");
            Assert.AreEqual(0, window.View.DiagnosticsFor("work").Count,
                "the repaired in-memory document clears the node diagnostic");
            CollectionAssert.AreEqual(diskBytes,
                File.ReadAllBytes(LegacyEditorCommands.FullPathOf(stored)),
                "validation itself must never write or rewrite the file");
        }

        [Test]
        public void Run_WaitableRun_PaintsLiveAndFinalStepStateOnNodeThroughRealRun()
        {
            var window = OpenWorkflow("run-wait-state.opweave.json",
                WorkflowDoc("nWait", "test.legacy.wait"));
            window.BuildView();

            var result = window.RunCommand();
            Assert.IsTrue(result.Ok, Describe(result));
            var runId = result.RunId!;
            RunTicks(1);

            var live = window.View!.StepStateFor("nWait");
            Assert.IsTrue(live is StepState.Running or StepState.Waiting,
                "the in-flight §E8 event must paint the node before completion; actual: " + live);
            Assert.IsNotNull(window.View.StepStateTextFor("nWait"));

            RunUntilTerminal(runId);
            Assert.AreEqual(RunState.Succeeded, _fixture.Host.Coordinator.StateOf(runId));
            Assert.AreEqual(StepState.Succeeded, window.View.StepStateFor("nWait"));
            Assert.AreEqual("step: Succeeded", window.View.StepStateTextFor("nWait"));
            window.RebuildView();
            Assert.AreEqual(StepState.Succeeded, window.View.StepStateFor("nWait"),
                "the final node-visible state survives a projection rebuild");
        }

        [Test]
        public void Run_PlanInputsAreEmpty_NoExecutionInputSurface()
        {
            var document = WorkflowDoc(
                "work", "test.legacy.mark", withInputBinding: true);
            var outcome = LegacyLiveValidation.Compile(document, ValidationMode.Static);

            Assert.AreEqual(1, document.Inputs.Count,
                "this row uses a declared workflow input rather than a no-input trivial case");
            Assert.AreEqual(1, document.InputBindings.Count,
                "the declared input is bound to an operation port");
            Assert.IsTrue(outcome.Report?.Ok == true,
                "the fixture must compile: " + string.Join(";", outcome.Diagnostics.Select(d => d.Code)));
            var token = outcome.Report!.Plan!.Inputs.ToToken() as JObject;
            Assert.IsNotNull(token, "the shared no-input surface is a JSON object");
            Assert.AreEqual(0, token!.Count,
                "the legacy Run surface passes no execution inputs even when the workflow declares inputs");
        }

        // SPEC §A6 / §H9 仕様 10: the lane passes no execution inputs, so at
        // Dry Run and Run a required input without a default is known to be
        // missing. Editing-time validation still treats inputs as not known.
        [Test]
        public void RequiredInputWithoutDefault_StopsDryRunAndRun_ButNotValidate()
        {
            var operation = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<ImmediateOperation>()
                .Single(o => o.Descriptor.Id == "test.legacy.mark");
            var window = OpenWorkflow("run-missing-input.opweave.json",
                WorkflowDoc("work", "test.legacy.mark", withInputBinding: true,
                    inputRequired: true, inputHasDefault: false));

            var validated = window.ValidateCommand();
            var dryRun = window.DryRunCommand();
            var run = window.RunCommand();

            Assert.IsTrue(validated.Ok, Describe(validated));
            foreach (var refused in new[] { dryRun, run })
            {
                Assert.IsFalse(refused.Ok, Describe(refused));
                Assert.That(refused.Diagnostics
                        .Where(d => d.Severity == Severity.Error).Select(d => d.Code),
                    Is.EqualTo(new[] { "OW-VAL-008" }));
            }
            Assert.IsNull(run.RunId);
            Assert.IsEmpty(_fixture.Host.Store.List(new RunQuery()).Value!);
            Assert.AreEqual(0, operation.ExecuteCalls);
        }

        // SPEC §A0 / §A1: the same holds for an optional input without a default
        // that feeds a required port; on an optional port it stays Missing.
        [TestCase(true)]
        [TestCase(false)]
        public void OptionalInputWithoutDefault_StopsDryRunAndRunOnARequiredPortOnly(
            bool portRequired)
        {
            var operation = new ImmediateOperation("test.legacy.seeded", portRequired);
            _fixture.Register(operation, '1');
            var window = OpenWorkflow("run-empty-input.opweave.json",
                WorkflowDoc("work", "test.legacy.seeded", withInputBinding: true,
                    inputHasDefault: false));

            var validated = window.ValidateCommand();
            var dryRun = window.DryRunCommand();
            var run = window.RunCommand();

            Assert.IsTrue(validated.Ok, Describe(validated));
            if (!portRequired)
            {
                Assert.IsTrue(dryRun.Ok, Describe(dryRun));
                Assert.IsTrue(run.Ok, Describe(run));
                RunUntilTerminal(run.RunId!);
                Assert.AreEqual(
                    RunState.Succeeded, _fixture.Host.Coordinator.StateOf(run.RunId!));
                Assert.IsNull(operation.SeenSeed);
                return;
            }
            foreach (var refused in new[] { dryRun, run })
            {
                Assert.IsFalse(refused.Ok, Describe(refused));
                var error = refused.Diagnostics.Single(d => d.Severity == Severity.Error);
                Assert.AreEqual("OW-VAL-005", error.Code);
                Assert.AreEqual("work", error.NodeId);
                Assert.AreEqual("seed", error.Port);
            }
            Assert.IsNull(run.RunId);
            Assert.IsEmpty(_fixture.Host.Store.List(new RunQuery()).Value!);
            Assert.AreEqual(0, operation.ExecuteCalls);
        }

        // SPEC §D9: the editor runs the saved child, and a save keeps everything
        // the document connects to its ports, with or without the child file.
        [Test]
        public void SubworkflowNode_RunsTheSavedChild_AndSavingKeepsItsConnections()
        {
            using var child = new SavedChildScenario(_fixture);
            const string file = "run-subworkflow.opweave.json";
            var document = child.Parent();
            var window = OpenWorkflow(file, WorkflowSerializer.Read(document.ToString()).Value!);

            foreach (var passed in new[] { window.ValidateCommand(), window.DryRunCommand() })
            {
                Assert.IsTrue(passed.Ok, Describe(passed));
            }
            Assert.IsEmpty(child.Ran);
            var run = window.RunCommand();
            Assert.IsTrue(run.Ok, Describe(run));
            RunUntilTerminal(run.RunId!);
            Assert.That(child.Ran, Is.EqualTo(SavedChildScenario.ExpectedRun));

            document["nodes"]![1]!["parameters"]!["text"] = "edited";
            Assert.IsTrue(window.SetParameterEdit("before", "text", "edited").Applied);
            window.SaveDocument();
            AssertSaved(file, document);

            child.DeleteChild();
            window = OpenWindow(StoredPath(file));
            var refusedRun = window.RunCommand();
            foreach (var refused in new[]
            {
                window.ValidateCommand(), window.DryRunCommand(), refusedRun,
            })
            {
                Assert.IsFalse(refused.Ok, Describe(refused));
                var error = refused.Diagnostics.Single(d => d.Severity == Severity.Error);
                Assert.AreEqual("OW-VAL-016 sub", error.Code + " " + error.NodeId);
            }
            Assert.IsNull(refusedRun.RunId);
            Assert.AreEqual(1, _fixture.Host.Store.List(new RunQuery()).Value!.Count);
            document["nodes"]![1]!["parameters"]!["text"] = "edited again";
            Assert.IsTrue(window.SetParameterEdit("before", "text", "edited again").Applied);
            window.SaveDocument();
            AssertSaved(file, document);
        }

        private void AssertSaved(string file, JObject expected) =>
            Assert.AreEqual(
                WorkflowSerializer.Read(expected.ToString()).Value!.Canonical.CanonicalText,
                WorkflowSerializer.Read(File.ReadAllText(LegacyEditorCommands.FullPathOf(
                    StoredPath(file)))).Value!.Canonical.CanonicalText);

        [TestCase(false)]
        [TestCase(true)]
        public void Run_OmittedInputWithDefault_ExecutesWithTheDefault(bool required)
        {
            var operation = _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<ImmediateOperation>()
                .Single(o => o.Descriptor.Id == "test.legacy.mark");
            var window = OpenWorkflow("run-default-input.opweave.json",
                WorkflowDoc("work", "test.legacy.mark", withInputBinding: true,
                    inputRequired: required));

            var dryRun = window.DryRunCommand();
            Assert.IsTrue(dryRun.Ok, Describe(dryRun));
            var run = window.RunCommand();
            Assert.IsTrue(run.Ok, Describe(run));
            RunUntilTerminal(run.RunId!);

            Assert.AreEqual(
                RunState.Succeeded, _fixture.Host.Coordinator.StateOf(run.RunId!));
            Assert.AreEqual("fallback", operation.SeenSeed);
        }

        [Test]
        public void Run_AcceptanceFailure_DoesNotAttachDisplay()
        {
            _fixture.ExtraGates.Add(new RefusingAcceptanceGate());
            var window = OpenWorkflow("run-acceptance-refusal.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));

            var result = window.RunCommand();

            Assert.IsFalse(result.Ok);
            Assert.IsTrue(result.Diagnostics.Any(d => d.Code == "OW-RUN-010"),
                "the acceptance refusal diagnostic must reach the action result");
            Assert.AreEqual(
                "Run was refused at acceptance: " +
                    "OW-RUN-010 acceptance refused by the fixture gate",
                window.ExecutionStatus, "the window shows the reason");
            Assert.IsNull(window.ExecutionDisplay.RunId,
                "a refused acceptance attaches no §E8 subscription");
            Assert.IsEmpty(_fixture.Host.Store.List(new RunQuery()).Value!,
                "the refusing gate runs before any Run side effect");
        }

        [Test]
        public void ValidateOrDryRun_EnvironmentUnavailable_ReportsRunnerNotReady()
        {
            LegacyLiveValidation.PolicyEnvironment = () => null;
            var window = OpenWorkflow("environment-missing.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));

            var validate = window.ValidateCommand();
            var dryRun = window.DryRunCommand();

            Assert.IsFalse(validate.Ok);
            StringAssert.Contains("not ready", validate.Message);
            Assert.IsFalse(dryRun.Ok);
            StringAssert.Contains("not ready", dryRun.Message);
        }

        [Test]
        public void Run_DefaultConfirmation_InBatchMode_DeclineFailsClosed()
        {
            if (!Application.isBatchMode)
            {
                Assert.Ignore("the default modal is interactive outside batch mode");
            }
            LegacyExecutionActions.ResetExecutionTestState();
            LegacyExecutionActions.RunnerHost = () => _fixture.Host;
            var window = OpenWorkflow("run-batch-default.opweave.json",
                WorkflowDoc("nAsk", "test.legacy.ask"));

            var result = window.RunCommand();

            Assert.IsFalse(result.Ok);
            Assert.IsTrue(result.Diagnostics.Any(d => d.Code == "OW-PERM-003"),
                "a non-interactive default confirmation must fail closed as decline");
            Assert.IsEmpty(_fixture.Host.Store.List(new RunQuery()).Value!,
                "the batch default never persists a Run");
            Assert.IsNull(window.ExecutionDisplay.RunId);
        }

        [Test]
        public void RunCommand_ExternalChangeReload_ExecutesReloadedDocument()
        {
            var stored = StoredPath("sync-reload-run.opweave.json");
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.lanemark"));
            var window = OpenWindow(stored);
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.diskmark"));
            LegacyJsonSync.ConflictChoiceProvider = _ =>
            {
                _promptCount++;
                return DocumentSyncChoice.ReloadJson;
            };

            var result = window.RunCommand();

            Assert.IsTrue(result.Ok, Describe(result));
            Assert.AreEqual(1, _promptCount);
            RunUntilTerminal(result.RunId!);
            Assert.AreEqual(1, ImmediateCalls("test.legacy.diskmark"),
                "the reload choice must execute the reloaded on-disk document");
            Assert.AreEqual(0, ImmediateCalls("test.legacy.lanemark"));
        }

        [Test]
        public void RunCommand_ExternalChangeOverwrite_ExecutesCurrentDocumentAfterBoundWrite()
        {
            var stored = StoredPath("sync-overwrite-run.opweave.json");
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.lanemark"));
            var window = OpenWindow(stored);
            window.RebuildFromDocument(WorkflowDoc("work", "test.legacy.lanemark", x: 40));
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.diskmark"));
            LegacyJsonSync.ConflictChoiceProvider = _ =>
            {
                _promptCount++;
                return DocumentSyncChoice.OverwriteJson;
            };

            var result = window.RunCommand();

            Assert.IsTrue(result.Ok, Describe(result));
            Assert.AreEqual(1, _promptCount);
            RunUntilTerminal(result.RunId!);
            Assert.AreEqual(1, ImmediateCalls("test.legacy.lanemark"),
                "the overwrite choice must execute the current edited document");
            Assert.AreEqual(0, ImmediateCalls("test.legacy.diskmark"));
        }

        [Test]
        public void RunCommand_ExternalChangeCancel_AbortsBeforeCompileConfirmationOrAcceptance()
        {
            var stored = StoredPath("sync-cancel-run.opweave.json");
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.lanemark"));
            var window = OpenWindow(stored);
            WriteDocument(stored, WorkflowDoc("work", "test.legacy.diskmark"));
            LegacyJsonSync.ConflictChoiceProvider = _ =>
            {
                _promptCount++;
                return DocumentSyncChoice.Cancel;
            };

            var result = window.RunCommand();

            Assert.IsFalse(result.Ok);
            Assert.AreEqual("Run cancelled: external changes were not resolved.", result.Message);
            Assert.AreEqual(1, _promptCount);
            Assert.AreEqual(0, _confirmCalls);
            Assert.IsEmpty(_fixture.Host.Store.List(new RunQuery()).Value!,
                "a cancelled pre-execution sync must not accept a Run");
            Assert.AreEqual(0, ImmediateCalls("test.legacy.lanemark"));
            Assert.AreEqual(0, ImmediateCalls("test.legacy.diskmark"));
        }

        [Test]
        public void TwoWindows_DelayedAndTerminalEvents_RouteOnlyToOwningRun()
        {
            // P07: two document windows share the same §E8 bus but track
            // different Run ids. A delayed step event and the terminal
            // event mutate only the owning window; the other document's
            // projection is untouched and terminal detach does not leak
            // across windows.
            var first = OpenWorkflow("route-a.opweave.json",
                WorkflowDoc("nWaitA", "test.legacy.wait"));
            var second = OpenWorkflow("route-b.opweave.json",
                WorkflowDoc("nWaitB", "test.legacy.wait"));
            first.BuildView();
            second.BuildView();
            var events = new CountingRunEvents();
            first.AttachExecutionDisplay(events, "run_route_a");
            second.AttachExecutionDisplay(events, "run_route_b");

            events.EmitStep(new StepStateChanged(
                "run_route_a", 1, "nWaitA", StepState.Waiting, 1));
            Assert.AreEqual(StepState.Waiting, first.View!.StepStateFor("nWaitA"),
                "the first window receives its delayed event");
            Assert.IsNull(second.View!.StepStateFor("nWaitB"),
                "the first Run's event never reaches the second document");

            events.EmitStep(new StepStateChanged(
                "run_route_b", 1, "nWaitB", StepState.Running, 1));
            Assert.AreEqual(StepState.Running, second.View.StepStateFor("nWaitB"),
                "the second window receives its own delayed event");
            Assert.AreEqual(StepState.Waiting, first.View.StepStateFor("nWaitA"),
                "the second Run's event never rewrites the first document");

            events.EmitRun(new RunStateChanged("run_route_a", RunState.Succeeded));
            Assert.AreEqual(StepState.Waiting, first.View.StepStateFor("nWaitA"),
                "the terminal event leaves the first Run's final node state visible");
            Assert.IsNull(first.ExecutionDisplay.RunId,
                "the terminal event detaches only the completed Run");
            Assert.AreEqual("run_route_b", second.ExecutionDisplay.RunId,
                "the second window remains subscribed to its in-flight Run");

            events.EmitStep(new StepStateChanged(
                "run_route_a", 1, "nWaitA", StepState.Failed, 1));
            Assert.AreEqual(StepState.Waiting, first.View.StepStateFor("nWaitA"),
                "a detached Run can no longer mutate the first document");
            events.EmitRun(new RunStateChanged("run_route_b", RunState.Cancelled));
            Assert.IsNull(second.ExecutionDisplay.RunId,
                "the second terminal event detaches its own window independently");
        }

        [Test]
        public void WindowClose_UnsubscribesExecutionDisplay()
        {
            var window = OpenWorkflow("close-unsubscribe.opweave.json",
                WorkflowDoc("work", "test.legacy.mark"));
            var events = new CountingRunEvents();
            window.AttachExecutionDisplay(events, "run_close_fixture");
            Assert.AreEqual(1, events.StepSubscriptions);
            Assert.AreEqual(1, events.RunSubscriptions);

            UnityEngine.Object.DestroyImmediate(window);
            _windows.Remove(window);

            Assert.AreEqual(0, events.StepSubscriptions,
                "closing/disabling the window must remove the step-state handler");
            Assert.AreEqual(0, events.RunSubscriptions,
                "closing/disabling the window must remove the run-state handler");
        }

        // ── fixtures ─────────────────────────────────────────────────

        private LegacyWorkflowWindow OpenWorkflow(
            string fileName, WorkflowDocument document)
        {
            var stored = StoredPath(fileName);
            WriteDocument(stored, document);
            return OpenWindow(stored);
        }

        private LegacyWorkflowWindow OpenWindow(string stored)
        {
            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNotNull(window, "the workflow must open");
            Track(window!);
            window!.PerformOpenCheck();
            return window;
        }

        private LegacyWorkflowWindow Track(LegacyWorkflowWindow window)
        {
            _windows.Add(window);
            if (window.IdentityKey is { } key && !_identities.Contains(key))
            {
                _identities.Add(key);
            }
            return window;
        }

        private void ClearIntentRecords()
        {
            var coordinator = new JsonSaveCoordinator(_projectRoot);
            foreach (var key in _identities)
            {
                var intent = coordinator.IntentPathFor(key);
                if (File.Exists(intent))
                {
                    File.Delete(intent);
                }
            }
            _identities.Clear();
        }

        private string StoredPath(string fileName) =>
            LegacyEditorCommands.ToStoredPath(Path.Combine(_dir, fileName));

        private void WriteDocument(string stored, WorkflowDocument document)
        {
            var full = LegacyEditorCommands.FullPathOf(stored);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, s_utf8.GetBytes(WorkflowSerializer.Write(document)));
        }

        private static WorkflowDocument WorkflowDoc(
            string nodeId,
            string operationId,
            bool connect = true,
            double x = 0,
            bool withPathParameter = false,
            bool withInputBinding = false,
            bool inputRequired = false,
            bool inputHasDefault = true)
        {
            var operationNode = new NodeData
            {
                Id = nodeId,
                Operation = operationId,
                Version = 1,
            };
            if (withPathParameter)
            {
                operationNode.Parameters = new Dictionary<string, JToken>
                {
                    ["path"] = RunnerHostFixture.Json(
                        "\"Assets/Temp/legacy-ask.txt\"").ToToken(),
                };
            }
            var data = new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.execution",
                Title = "Execution fixture",
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    operationNode,
                },
                ControlEdges = connect
                    ? new List<ControlEdge> { new ControlEdge("start", nodeId) }
                    : new List<ControlEdge>(),
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(x, 0),
                        [nodeId] = new LayoutNodePosition(220, 0),
                    },
                    new List<LayoutNote>()),
            };
            if (withInputBinding)
            {
                data.Inputs = new List<WorkflowInput>
                {
                    new WorkflowInput(
                        "seed", "core.String", inputRequired,
                        inputHasDefault
                            ? RunnerHostFixture.Json("\"fallback\"")
                            : null),
                };
                data.InputBindings = new List<InputBinding>
                {
                    new InputBinding("seed", new PortRef(nodeId, "seed")),
                };
            }
            return WorkflowDocument.Create(data).Value!;
        }

        // One approved ask followed by a controlled scene mutation. The ask
        // puts real approval evidence in the journal; the second Operation's
        // GameObject is the tangible Unity side effect Undo must not revert.
        private static WorkflowDocument UndoBoundaryWorkflowDoc() =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.execution.undo",
                Title = "Undo execution boundary fixture",
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "nAsk", Operation = "test.legacy.ask", Version = 1 },
                    new NodeData
                    {
                        Id = "nSideEffect",
                        Operation = "test.legacy.undoeffect",
                        Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "nAsk"),
                    new ControlEdge("nAsk", "nSideEffect"),
                },
            }).Value!;

        private static WorkflowDocument TwoAskWorkflowDoc()
        {
            return WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.execution.approval",
                Title = "Execution approval fixture",
                Inputs = new List<WorkflowInput>
                {
                    new WorkflowInput("approvalNote", "core.String", false),
                },
                InputBindings = new List<InputBinding>
                {
                    new InputBinding("approvalNote", new PortRef("nAskCode", "note")),
                },
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData
                    {
                        Id = "nAskDelete",
                        Operation = "test.legacy.ask",
                        Version = 1,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["path"] = RunnerHostFixture.Json(
                                "\"Assets/Temp/legacy-ask.txt\"").ToToken(),
                        },
                    },
                    new NodeData
                    {
                        Id = "nAskCode",
                        Operation = "test.legacy.askcode",
                        Version = 1,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["path"] = RunnerHostFixture.Json(
                                "\"Assets/Temp/legacy-code.txt\"").ToToken(),
                        },
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "nAskDelete"),
                    new ControlEdge("nAskDelete", "nAskCode"),
                },
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(0, 0),
                        ["nAskDelete"] = new LayoutNodePosition(220, 0),
                        ["nAskCode"] = new LayoutNodePosition(440, 0),
                    },
                    new List<LayoutNote>()),
            }).Value!;
        }

        private void RunTicks(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var tick = _fixture.Host.Tick();
                Assert.IsTrue(tick.Ok, "Tick failed: " + tick.Diagnostics.Count);
            }
        }

        private void RunUntilTerminal(string runId)
        {
            for (var i = 0; i < 20; i++)
            {
                var state = _fixture.Host.Coordinator.StateOf(runId);
                if (state is RunState.Succeeded or RunState.Failed or RunState.Cancelled)
                {
                    return;
                }
                _fixture.Clock.Advance(TimeSpan.FromMilliseconds(2));
                var tick = _fixture.Host.Tick();
                Assert.IsTrue(tick.Ok, "Tick failed");
            }
        }

        // A deterministic content fingerprint of every file in the fixture
        // host root: relative path + SHA-256, ordered by path. Undo/Redo must
        // produce no journal, approval, lock, residue or debug-log write, so
        // the whole store is compared rather than a few guessed filenames.
        private static List<string> StoreFingerprint(string root)
        {
            var entries = new List<string>();
            if (!Directory.Exists(root))
            {
                return entries;
            }
            foreach (var path in Directory.GetFiles(
                root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                var bytes = File.ReadAllBytes(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                var hash = BitConverter.ToString(sha.ComputeHash(bytes));
                var relative = path.Substring(root.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace(Path.DirectorySeparatorChar, '/');
                entries.Add(relative + "|" + bytes.Length + "|" + hash);
            }
            return entries;
        }

        private int ImmediateCalls(string operationId) =>
            _fixture.Operations
                .Select(o => o.Implementation)
                .OfType<ImmediateOperation>()
                .Single(o => o.Descriptor.Id == operationId)
                .ExecuteCalls;

        private static string Describe(LegacyExecutionResult result) =>
            result.Message + " [" + string.Join(
                "; ", result.Diagnostics.Select(d => d.Code + " " + d.Message)) + "]";

        private class ImmediateOperation : IOperation
        {
            internal ImmediateOperation(string id, bool seedRequired = false)
            {
                Descriptor = Op.Define(id, 1)
                    .Summary("Immediate execution fixture.")
                    .Input("seed", "core.String", seedRequired)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public OperationDescriptor Descriptor { get; }
            internal int ExecuteCalls { get; private set; }
            internal string? SeenSeed { get; private set; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                    RunnerHostFixture.Json("{}"));

            public StepResult Execute(StepContext ctx)
            {
                ExecuteCalls++;
                SeenSeed = ctx.IsPresent("seed") ? ctx.Get<string>("seed") : null;
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private static void DestroyUndoSideEffectFixture()
        {
            var existing = GameObject.Find(UndoSideEffectOperation.ObjectName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }
        }

        // A real executed Unity side effect under the fixture host: creating
        // this scene object is deliberately outside the WorkflowDocument, so
        // the T-W5.1-10 boundary test can prove document Undo leaves it alone.
        private sealed class UndoSideEffectOperation : IOperation
        {
            internal const string ObjectName = "LegacyUndoSideEffectFixture";

            internal UndoSideEffectOperation()
            {
                Descriptor = Op.Define("test.legacy.undoeffect", 1)
                    .Summary("Create a controlled scene object for the undo boundary test.")
                    .Effects(EffectNames.SceneModify)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                    RunnerHostFixture.Json("{}"));

            public StepResult Execute(StepContext ctx)
            {
                if (GameObject.Find(ObjectName) == null)
                {
                    _ = new GameObject(ObjectName);
                }
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private sealed class AskDeleteOperation : IOperation
        {
            internal AskDeleteOperation()
            {
                Descriptor = Op.Define("test.legacy.ask", 1)
                    .Summary("Ask fixture declaring asset.delete.")
                    .Input("path", "core.String", required: false)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.AssetDelete)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public OperationDescriptor Descriptor { get; }
            internal int ExecuteCalls { get; private set; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                    RunnerHostFixture.Json("{}"));

            public StepResult Execute(StepContext ctx)
            {
                ExecuteCalls++;
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private sealed class AskCodeOperation : IOperation
        {
            internal AskCodeOperation()
            {
                Descriptor = Op.Define("test.legacy.askcode", 1)
                    .Summary("Ask fixture declaring code.write.")
                    .Input("path", "core.String", required: false)
                    .Input("note", "core.String", required: false)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.CodeWrite)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public OperationDescriptor Descriptor { get; }
            internal int ExecuteCalls { get; private set; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                    RunnerHostFixture.Json("{}"));

            public StepResult Execute(StepContext ctx)
            {
                ExecuteCalls++;
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private sealed class PlannedChangeOperation : IOperation
        {
            internal PlannedChangeOperation()
            {
                Descriptor = Op.Define("test.legacy.plan", 1)
                    .Summary("Dry-run fixture reporting a planned change.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public OperationDescriptor Descriptor { get; }
            internal int PreflightCalls { get; private set; }
            internal int ExecuteCalls { get; private set; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx)
            {
                PreflightCalls++;
                return new PreflightResult(
                    Array.Empty<Diagnostic>(),
                    new[]
                    {
                        new PlannedChange(
                            "nPlanned", "asset.write",
                            "Assets/dryrun.txt", EffectNames.AssetModify),
                    },
                    RunnerHostFixture.Json("{}"));
            }

            public StepResult Execute(StepContext ctx)
            {
                ExecuteCalls++;
                return StepResult.Succeeded();
            }

            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private sealed class RefusingAcceptanceGate : IRunAcceptanceGate
        {
            public Result<Unit> Admit(RunAcceptanceRequest request) =>
                Result<Unit>.Failure(new Diagnostic(
                    "OW-RUN-010", Severity.Error, "acceptance refused by the fixture gate"));
        }

        private sealed class CountingRunEvents : IRunEvents
        {
            private Action<RunStateChanged>? _runStateChanged;
            private Action<StepStateChanged>? _stepStateChanged;

            internal int RunSubscriptions { get; private set; }
            internal int StepSubscriptions { get; private set; }

            public event Action<RunStateChanged>? RunStateChanged
            {
                add { _runStateChanged += value; RunSubscriptions++; }
                remove { _runStateChanged -= value; RunSubscriptions--; }
            }

            public event Action<StepStateChanged>? StepStateChanged
            {
                add { _stepStateChanged += value; StepSubscriptions++; }
                remove { _stepStateChanged -= value; StepSubscriptions--; }
            }


            internal void EmitStep(StepStateChanged change) =>
                _stepStateChanged?.Invoke(change);

            internal void EmitRun(RunStateChanged change) =>
                _runStateChanged?.Invoke(change);

#pragma warning disable CS0067
            public event Action<RunLogEntry>? LogAppended;
            public event Action<IReadOnlyList<RegistryChange>>? RegistryChanged;
#pragma warning restore CS0067
        }

        private sealed class StubRunEvents : IRunEvents
        {
#pragma warning disable CS0067 // the attach-only fixture never publishes
            public event Action<RunStateChanged>? RunStateChanged;
            public event Action<StepStateChanged>? StepStateChanged;
            public event Action<RunLogEntry>? LogAppended;
            public event Action<IReadOnlyList<RegistryChange>>? RegistryChanged;
#pragma warning restore CS0067
        }
    }
}
