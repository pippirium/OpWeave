#nullable enable

using System.Collections.Generic;
using System.Linq;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.Core.Runtime;
using OpWeave.UnityAdapter;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The outcome of a <see cref="DocumentRunAcceptance.Accept"/>: the
    /// fixed English summary the caller's action surface displays plus
    /// the diagnostics the attempt produced — refusal reasons included —
    /// and the Run id when one was accepted.
    /// </summary>
    internal sealed class DocumentRunAcceptResult
    {
        internal DocumentRunAcceptResult(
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

        /// <summary>Whether the Run was accepted.</summary>
        internal bool Ok { get; }

        /// <summary>The fixed English summary the action surface displays.</summary>
        internal string Message { get; }

        /// <summary>The diagnostics the attempt produced — refusal reasons included.</summary>
        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        /// <summary>The Run the action accepted, when one exists.</summary>
        internal string? RunId { get; }
    }

    /// <summary>
    /// The presentation-neutral runner-acceptance seam of SPEC §H8 item
    /// 2's Run action: the pre-start ask-effect consent check, the
    /// production <see cref="OpWeaveRunnerHost.AcceptRun"/> gate chain and
    /// the human-only approval of an awaiting-approval handle. Every
    /// document surface feeds its compiled Plan through this same path;
    /// presentation owns the consent prompt itself and any display
    /// attachment.
    /// </summary>
    internal static class DocumentRunAcceptance
    {
        /// <summary>
        /// Accepts <paramref name="plan"/> for <paramref name="document"/>
        /// through the production runner host's gate chain.
        /// <paramref name="preStartConfirmed"/> is the surface's answer to
        /// the SPEC §H4 item 4 pre-start confirmation: with asks on the
        /// Plan and no confirmed consent the Run starts nothing and
        /// surfaces OW-PERM-003. An accepted Run with asks is approved
        /// through the same human-only journal path the Run Viewer uses,
        /// the approval bound to exactly this planHash (SPEC §H4 item 3).
        /// </summary>
        /// <exception cref="System.ArgumentNullException">Any argument is null.</exception>
        internal static DocumentRunAcceptResult Accept(
            OpWeaveRunnerHost host,
            CompiledPlan plan,
            WorkflowDocument document,
            bool preStartConfirmed)
        {
            if (host is null)
            {
                throw new System.ArgumentNullException(nameof(host));
            }
            if (plan is null)
            {
                throw new System.ArgumentNullException(nameof(plan));
            }
            if (document is null)
            {
                throw new System.ArgumentNullException(nameof(document));
            }
            if (plan.Approvals.Count > 0 && !preStartConfirmed)
            {
                var declined = new List<Diagnostic>
                {
                    ErrorCodes.Create(
                        ErrorCodes.OW_PERM_003,
                        "The Run was not started: its ask effects were declined."),
                };
                return new DocumentRunAcceptResult(
                    false,
                    "Run declined: " + plan.Approvals.Count +
                    " ask effect(s) were not approved (OW-PERM-003).",
                    declined);
            }
            var accepted = host.AcceptRun(
                plan,
                document,
                ActorKind.Human,
                // planHash-bound (SPEC §D7 item 7); queue: the surface's
                // Run waits in the §E2 item 2 queue rather than refusing
                // a busy Runner outright.
                new AcceptOptions(plan.PlanHash, Queue: true));
            if (!accepted.Ok || accepted.Value is null)
            {
                // The action surfaces display the message alone.
                var reasons = accepted.Diagnostics
                    .Where(diagnostic => diagnostic.Severity == Severity.Error)
                    .Select(diagnostic => diagnostic.Code + " " + diagnostic.Message);
                return new DocumentRunAcceptResult(
                    false,
                    "Run was refused at acceptance: " + string.Join("; ", reasons),
                    accepted.Diagnostics);
            }
            var handle = accepted.Value;
            if (handle.State == RunState.AwaitingApproval)
            {
                var approved = host.Approvals.Approve(handle.RunId, plan.PlanHash);
                if (!approved.Ok || approved.Value is null)
                {
                    return new DocumentRunAcceptResult(
                        false,
                        "Run " + handle.RunId + " is awaiting approval but the " +
                        "approval decision failed.",
                        approved.Diagnostics,
                        handle.RunId);
                }
                handle = approved.Value;
            }
            return new DocumentRunAcceptResult(
                true,
                "Run " + handle.RunId + " accepted (" + handle.State + ").",
                accepted.Diagnostics,
                handle.RunId);
        }
    }
}
