#nullable enable

// T-W5.1-06 [Edit] production: the SPEC §H9 仕様 10 execution commands
// of the legacy document lane. The action layer reuses the lane's single
// DocumentValidation compile wiring and the presentation-neutral
// DocumentRunAcceptance gate — never a second validation, approval or
// execution engine. Presentation-only seams (the lane-local confirmation
// panel and the Run Viewer menu command) stay substitutable so the
// EditMode fixture can run the real runner host without a modal.

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.DocumentServices;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The outcome one SPEC §H9 仕様 10 action reports: the fixed English
    /// summary the window displays, the diagnostics the attempt produced
    /// and the Run id when the action accepted or cancelled one. Errors
    /// cross the action boundary as data, never as exceptions.
    /// </summary>
    internal sealed class LegacyExecutionResult
    {
        internal LegacyExecutionResult(
            bool ok,
            string message,
            IReadOnlyList<Diagnostic> diagnostics,
            string? runId = null)
        {
            Ok = ok;
            Message = message;
            Diagnostics = diagnostics;
            RunId = runId;
        }

        /// <summary>Whether the action completed its requested effect.</summary>
        internal bool Ok { get; }

        /// <summary>The fixed English summary the action surface displays.</summary>
        internal string Message { get; }

        /// <summary>The diagnostics the attempt produced — refusal reasons included.</summary>
        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        /// <summary>The Run the action accepted or cancelled, when one exists.</summary>
        internal string? RunId { get; }

        internal static LegacyExecutionResult Passed(
            string message,
            IReadOnlyList<Diagnostic> diagnostics,
            string? runId = null) =>
            new LegacyExecutionResult(true, message, diagnostics, runId);

        internal static LegacyExecutionResult Failed(
            string message,
            IReadOnlyList<Diagnostic> diagnostics,
            string? runId = null) =>
            new LegacyExecutionResult(false, message, diagnostics, runId);
    }

    /// <summary>
    /// Validate, Dry Run, Run, Cancel and open Run Viewer for the legacy
    /// lane (SPEC §H9 仕様 10). Run validates the edited in-memory
    /// document through <see cref="LegacyLiveValidation.Compile"/>,
    /// applies the SPEC §H4 item 4 pre-start confirmation when the Plan
    /// asks approval, feeds the shared <see cref="DocumentRunAcceptance"/>
    /// path and attaches the window's §E8 display only after acceptance.
    /// </summary>
    internal static class LegacyExecutionActions
    {
        /// <summary>The fixed English reason a GUI Cancel journals.</summary>
        internal const string CancelReasonText = "Cancelled from the legacy workflow editor.";

        /// <summary>The menu path the open-Run-Viewer action executes.</summary>
        internal const string RunViewerMenuPath = "Window/OpWeave/Runs";

        // The production bindings are held as single delegate instances:
        // reset and occupancy inspection use reference identity, so a
        // method-group conversion at each use can never masquerade as the
        // production binding after a test substitution (the lane's
        // sync-seam discipline).
        private static readonly Func<OpWeaveRunnerHost?> s_defaultRunnerHost =
            DefaultRunnerHost;
        private static readonly Func<RunApprovalDetail, bool> s_defaultConfirmAskEffects =
            DefaultConfirmAskEffects;
        private static readonly Action s_defaultOpenRunViewerCommand =
            DefaultOpenRunViewerCommand;

        /// <summary>The installed runner host, or null when the adapter bootstrap has not produced one in this domain.</summary>
        internal static Func<OpWeaveRunnerHost?> RunnerHost = s_defaultRunnerHost;

        /// <summary>
        /// The SPEC §H4 item 4 confirmation: invoked once per Run with the
        /// detail of EVERY ask effect the Plan carries; the Run starts only
        /// when it returns true. Production binds the lane-local modal;
        /// tests install a scripted answer.
        /// </summary>
        internal static Func<RunApprovalDetail, bool> ConfirmAskEffects =
            s_defaultConfirmAskEffects;

        /// <summary>
        /// The open-Run-Viewer command — EditorApplication.ExecuteMenuItem
        /// in production; a test substitutes a counter. The production
        /// assembly intentionally has no OpWeave.Viewer reference (SPEC §H9
        /// 構成 1).
        /// </summary>
        internal static Action OpenRunViewerCommand = s_defaultOpenRunViewerCommand;

        /// <summary>Restores every production binding (test teardown).</summary>
        internal static void ResetExecutionTestState()
        {
            RunnerHost = s_defaultRunnerHost;
            ConfirmAskEffects = s_defaultConfirmAskEffects;
            OpenRunViewerCommand = s_defaultOpenRunViewerCommand;
        }

        /// <summary>The mutable static seam occupancy inspectability half of the lane's isolation contract.</summary>
        internal static IReadOnlyDictionary<string, int> ExecutionSeamOccupancy()
        {
            return new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["RunnerHost"] = ReferenceEquals(RunnerHost, s_defaultRunnerHost) ? 0 : 1,
                ["ConfirmAskEffects"] = ReferenceEquals(
                    ConfirmAskEffects, s_defaultConfirmAskEffects) ? 0 : 1,
                ["OpenRunViewerCommand"] = ReferenceEquals(
                    OpenRunViewerCommand, s_defaultOpenRunViewerCommand) ? 0 : 1,
            };
        }

        /// <summary>
        /// The Validate action: the §D static pass over the edited document
        /// — the same compile wiring the live validation runs — with the
        /// diagnostics published onto the nodes they name.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
        internal static LegacyExecutionResult Validate(LegacyWorkflowWindow window)
        {
            if (window is null)
            {
                throw new ArgumentNullException(nameof(window));
            }
            if (window.Document is not { } document)
            {
                return LegacyExecutionResult.Failed(
                    "Validate: no workflow document is open.",
                    Array.Empty<Diagnostic>());
            }
            var outcome = LegacyLiveValidation.Compile(document, ValidationMode.Static);
            if (outcome.EnvironmentUnavailable || outcome.RegistryUnavailable)
            {
                return RunnerNotReady("Validate", outcome.Diagnostics);
            }
            window.PublishValidationDiagnostics(outcome.Diagnostics);
            var errors = CountErrors(outcome.Diagnostics);
            return errors == 0
                ? LegacyExecutionResult.Passed("Validation passed.", outcome.Diagnostics)
                : LegacyExecutionResult.Failed(
                    "Validation failed: " + errors + " error(s).", outcome.Diagnostics);
        }

        /// <summary>
        /// The Dry Run action: the §D8 Preflight-only pass over the edited
        /// document — planned changes are reported, never applied (the SPEC
        /// §D8 guarantee is <c>"none"</c>).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
        internal static LegacyExecutionResult DryRun(LegacyWorkflowWindow window)
        {
            if (window is null)
            {
                throw new ArgumentNullException(nameof(window));
            }
            if (window.Document is not { } document)
            {
                return LegacyExecutionResult.Failed(
                    "Dry Run: no workflow document is open.",
                    Array.Empty<Diagnostic>());
            }
            var outcome = LegacyLiveValidation.Compile(document, ValidationMode.DryRun);
            if (outcome.EnvironmentUnavailable || outcome.RegistryUnavailable)
            {
                return RunnerNotReady("Dry Run", outcome.Diagnostics);
            }
            window.PublishValidationDiagnostics(outcome.Diagnostics);
            var report = outcome.Report;
            var errors = CountErrors(outcome.Diagnostics);
            if (errors > 0 || report is null || !report.Ok)
            {
                return LegacyExecutionResult.Failed(
                    "Dry Run failed: " + errors + " error(s).", outcome.Diagnostics);
            }
            var planned = report.PlannedChanges ??
                (IReadOnlyList<PlannedChange>)Array.Empty<PlannedChange>();
            for (var i = 0; i < planned.Count; i++)
            {
                Debug.Log(
                    "OpWeave Dry Run: node '" + planned[i].NodeId + "' would " +
                    planned[i].Kind + " " + planned[i].Target +
                    " (" + planned[i].Effect + ").");
            }
            return LegacyExecutionResult.Passed(
                "Dry Run passed: " + planned.Count +
                " planned change(s); guarantee: " + report.Guarantee + ".",
                outcome.Diagnostics);
        }

        /// <summary>
        /// The Run action: validates the edited document, applies the SPEC
        /// §H4 item 4 pre-start confirmation when the Plan asks approval —
        /// every ask effect listed and approved together — and feeds the
        /// Plan to the shared acceptance path. Declining the panel starts
        /// nothing and surfaces OW-PERM-003; only an accepted Run attaches
        /// the window's §E8 StepState display.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
        internal static LegacyExecutionResult Run(LegacyWorkflowWindow window)
        {
            if (window is null)
            {
                throw new ArgumentNullException(nameof(window));
            }
            if (window.Document is not { } document)
            {
                return LegacyExecutionResult.Failed(
                    "Run: no workflow document is open.",
                    Array.Empty<Diagnostic>());
            }
            var host = RunnerHost();
            if (host is null)
            {
                return LegacyExecutionResult.Failed(
                    "Run could not start: the OpWeave runner is not installed in this Editor.",
                    Array.Empty<Diagnostic>());
            }
            var outcome = LegacyLiveValidation.Compile(document, ValidationMode.Static);
            if (outcome.EnvironmentUnavailable || outcome.RegistryUnavailable)
            {
                return RunnerNotReady("Run", outcome.Diagnostics);
            }
            // The fresh diagnostics land on the nodes they name either way —
            // a refusal shows the failing set, an accepted Run clears a stale
            // badge the last pass left. Execution state is never written here.
            window.PublishValidationDiagnostics(outcome.Diagnostics);
            var report = outcome.Report;
            if (report is null || !report.Ok || report.Plan is null)
            {
                return LegacyExecutionResult.Failed(
                    "Run refused: the workflow document does not validate.",
                    outcome.Diagnostics);
            }
            var plan = report.Plan;
            var preStartConfirmed = true;
            if (plan.Approvals.Count > 0)
            {
                // SPEC §H4 item 4: one pre-start confirmation listing every
                // ask effect the Plan carries. The detail is the same
                // RunApprovalDetail the Run Viewer's approval screen renders,
                // minus a Run id — none exists yet.
                var detail = RunApprovalDetail.Build(
                    "", plan, outcome.Snapshot, null);
                preStartConfirmed = ConfirmAskEffects(detail);
                if (!preStartConfirmed)
                {
                    Debug.LogWarning(
                        "OW-PERM-003: The Run was not started: its ask effects were declined.");
                }
            }
            var accepted = DocumentRunAcceptance.Accept(
                host, plan, outcome.Document!, preStartConfirmed);
            if (!accepted.Ok)
            {
                return LegacyExecutionResult.Failed(
                    accepted.Message, accepted.Diagnostics, accepted.RunId);
            }
            window.AttachExecutionDisplay(host.Events, accepted.RunId!);
            return LegacyExecutionResult.Passed(
                accepted.Message, accepted.Diagnostics, accepted.RunId);
        }

        /// <summary>
        /// The Cancel action: cancels the Run this window's display currently
        /// tracks through the Core journaled cancel path. A missing runner
        /// host never drops the tracked run id as a side effect.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
        internal static LegacyExecutionResult Cancel(LegacyWorkflowWindow window)
        {
            if (window is null)
            {
                throw new ArgumentNullException(nameof(window));
            }
            var runId = window.ExecutionDisplay.RunId;
            if (runId is null)
            {
                return LegacyExecutionResult.Failed(
                    "Cancel: this workflow tracks no Run.",
                    Array.Empty<Diagnostic>());
            }
            var host = RunnerHost();
            if (host is null)
            {
                return LegacyExecutionResult.Failed(
                    "Cancel could not run: the OpWeave runner is not installed in this Editor.",
                    Array.Empty<Diagnostic>(),
                    runId);
            }
            var cancelled = host.Coordinator.Cancel(runId, CancelReasonText);
            return cancelled.Ok
                ? LegacyExecutionResult.Passed(
                    "Cancel requested for Run " + runId + ".",
                    cancelled.Diagnostics,
                    runId)
                : LegacyExecutionResult.Failed(
                    "Cancel failed for Run " + runId + ".",
                    cancelled.Diagnostics,
                    runId);
        }

        /// <summary>The open-Run-Viewer action (SPEC §H9 仕様 10, §H5).</summary>
        internal static LegacyExecutionResult OpenRunViewer()
        {
            OpenRunViewerCommand();
            return LegacyExecutionResult.Passed(
                "Run Viewer opened.", Array.Empty<Diagnostic>());
        }

        // ── internals ─────────────────────────────────────────────────

        private static LegacyExecutionResult RunnerNotReady(
            string action, IReadOnlyList<Diagnostic> diagnostics) =>
            LegacyExecutionResult.Failed(
                action + " could not run: the OpWeave runner is not ready in this Editor.",
                diagnostics);

        private static int CountErrors(IReadOnlyList<Diagnostic> diagnostics)
        {
            var count = 0;
            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.Severity == Severity.Error)
                {
                    count++;
                }
            }
            return count;
        }

        private static OpWeaveRunnerHost? DefaultRunnerHost() =>
            OpWeaveRunnerHost.Current;

        private static void DefaultOpenRunViewerCommand()
        {
            EditorApplication.ExecuteMenuItem(RunViewerMenuPath);
        }

        private static bool DefaultConfirmAskEffects(RunApprovalDetail detail)
        {
            if (detail is null)
            {
                throw new ArgumentNullException(nameof(detail));
            }
            if (Application.isBatchMode)
            {
                // No human can answer in a non-interactive Editor — decline
                // rather than block, the same fail-closed rule the GTK lane
                // applies (SPEC §H4 item 4).
                return false;
            }
            return LegacyRunConfirmWindow.ShowModal(detail) ==
                LegacyRunConfirmWindow.Choice.Run;
        }
    }
}
