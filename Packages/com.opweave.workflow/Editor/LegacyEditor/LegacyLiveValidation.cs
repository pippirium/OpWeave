#nullable enable

// T-W5.1-05 [Edit] production: the §H9 仕様 7 live validation — a
// document change arms the 300 ms quiet window of SPEC §H8 item 1's
// rule; the deferred pass then runs DocumentValidation.Compile (the
// presentation-neutral shared pipeline) and the window maps the
// flattened diagnostics by Diagnostic.NodeId onto node badges, the
// rest into its list. Mirrors GraphLiveValidation's Clock/Schedule/
// PolicyEnvironment seams so EditMode tests run the debounce
// deterministically without a window.

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The debounce and compile driver for the legacy lane's live
    /// validation (SPEC §H9 仕様 7). The window owns a
    /// <see cref="Debounce"/> state object and a
    /// <c>deliver</c> callback that hands the fresh diagnostics to the
    /// view's badge set and its diagnostics list; this type owns only
    /// the timing and the shared compile call.
    /// </summary>
    internal static class LegacyLiveValidation
    {
        /// <summary>The 300 ms quiet window of SPEC §H8 item 1, in seconds.</summary>
        internal const double DebounceSeconds = 0.3;

        // ── Test seams — the GraphLiveValidation pattern (SPEC §H8 test).
        // Production binds the editor clock and a delayCall pump; the
        // EditMode suite binds a manual clock and a captured action so the
        // debounce runs deterministically without a window.
        internal static Func<double> Clock =
            () => EditorApplication.timeSinceStartup;

        /// <summary>Queues <paramref name="action"/> to run once <see cref="Clock"/> reaches <paramref name="dueAt"/>.</summary>
        internal static Action<double, Action> Schedule = DefaultSchedule;

        /// <summary>The settings-derived policy environment; null when the runner host is not installed in this domain.</summary>
        internal static Func<Result<RunPolicyEnvironment>?> PolicyEnvironment =
            DefaultPolicyEnvironment;

        // Test helpers over the PolicyEnvironment seam: the EditMode
        // test assembly does not reference OpWeave.UnityAdapter, so its
        // fixtures cannot name RunPolicyEnvironment — probing and
        // overriding the environment goes through these wrappers.
        internal static bool PolicyEnvironmentOk()
        {
            var environment = PolicyEnvironment();
            return environment.HasValue && environment.Value.Ok;
        }

        internal static void SetPolicyEnvironmentUnavailable() =>
            PolicyEnvironment = () => null;

        /// <summary>Restores the production bindings (test teardown).</summary>
        internal static void ResetLiveValidationTestState()
        {
            Clock = () => EditorApplication.timeSinceStartup;
            Schedule = DefaultSchedule;
            PolicyEnvironment = DefaultPolicyEnvironment;
        }

        /// <summary>
        /// One window's debounce state: the quiet-window deadline, the
        /// booked re-arm flag and the last emitted set — kept so the
        /// window can re-publish the current verdicts across a view
        /// rebuild without recompiling.
        /// </summary>
        internal sealed class Debounce
        {
            /// <summary>The <see cref="Clock"/> time the quiet window ends; -1 while idle.</summary>
            internal double DueAt = -1;

            /// <summary>A deferred pass is already queued.</summary>
            internal bool Scheduled;

            /// <summary>The diagnostics the last pass emitted.</summary>
            internal IReadOnlyList<Diagnostic> Latest =
                Array.Empty<Diagnostic>();
        }

        /// <summary>
        /// A document change: re-arms the quiet window and, when no
        /// deferred pass is queued yet, schedules one. The previous
        /// verdicts stay visible for the quiet window — a rebuild never
        /// blanks them.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static void OnDocumentChanged(Debounce state, Action deliver)
        {
            if (state is null)
            {
                throw new ArgumentNullException(nameof(state));
            }
            if (deliver is null)
            {
                throw new ArgumentNullException(nameof(deliver));
            }
            state.DueAt = Clock() + DebounceSeconds;
            if (!state.Scheduled)
            {
                state.Scheduled = true;
                ArmPoke(state, deliver);
            }
        }

        /// <summary>
        /// The deferred pass: compiles <paramref name="document"/> through
        /// <see cref="DocumentValidation.Compile"/> with the lane's policy
        /// environment and snapshot seams and hands the flattened
        /// diagnostics to <paramref name="deliver"/>. An unavailable
        /// policy environment or snapshot keeps the last verdicts —
        /// matching the Graph Toolkit lane's rule, no fresh set is
        /// misreported.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static void ValidateNow(
            Debounce state,
            WorkflowDocument document,
            Action<IReadOnlyList<Diagnostic>> deliver)
        {
            if (state is null)
            {
                throw new ArgumentNullException(nameof(state));
            }
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (deliver is null)
            {
                throw new ArgumentNullException(nameof(deliver));
            }
            var outcome = Compile(document, ValidationMode.Static);
            if (!outcome.EnvironmentUnavailable && !outcome.RegistryUnavailable)
            {
                state.Latest = outcome.Diagnostics;
                deliver(state.Latest);
            }
        }

        /// <summary>
        /// The lane's one compile wiring: the edited in-memory document is
        /// the producer, the policy environment is the runner host's
        /// settings-derived environment, the Registry snapshot is the
        /// lane's shared publication seam and the actor is the human at the
        /// GUI. Live validation and every execution command share exactly
        /// this producer/policy/snapshot/mode/actor path (SPEC §H9 仕様 10,
        /// §H8 items 1-2); they differ in <paramref name="inputs"/> only:
        /// the lane passes no execution inputs, which is
        /// <see cref="DocumentValidation.NoInputs"/> for Dry Run and Run and
        /// null — not known yet — while editing.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static DocumentCompileOutcome Compile(
            WorkflowDocument document, ValidationMode mode, JsonValue? inputs = null)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            return DocumentValidation.Compile(
                () => Result<WorkflowDocument>.Success(document),
                PolicyEnvironment,
                LegacyJsonSync.RegistrySnapshotSource,
                mode,
                ActorKind.Human,
                inputs);
        }

        /// <summary>
        /// Maps <paramref name="diagnostics"/> by
        /// <see cref="Diagnostic.NodeId"/> into the badge sets the view
        /// consumes — node ids that resolve to document nodes get their
        /// sets; the rest (null node ids, ids naming no node) land in
        /// <paramref name="unmapped"/> for the window's list (SPEC §H9
        /// 仕様 7).
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static void SplitByNode(
            WorkflowDocument document,
            IReadOnlyList<Diagnostic> diagnostics,
            Dictionary<string, IReadOnlyList<Diagnostic>> byNode,
            List<Diagnostic> unmapped)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (diagnostics is null)
            {
                throw new ArgumentNullException(nameof(diagnostics));
            }
            if (byNode is null)
            {
                throw new ArgumentNullException(nameof(byNode));
            }
            if (unmapped is null)
            {
                throw new ArgumentNullException(nameof(unmapped));
            }
            byNode.Clear();
            unmapped.Clear();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in document.Nodes)
            {
                ids.Add(node.Id);
            }
            var grouped = new Dictionary<string, List<Diagnostic>>(
                StringComparer.Ordinal);
            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.NodeId is { } nodeId && ids.Contains(nodeId))
                {
                    if (!grouped.TryGetValue(nodeId, out var set))
                    {
                        set = new List<Diagnostic>();
                        grouped[nodeId] = set;
                    }
                    set.Add(diagnostic);
                }
                else
                {
                    unmapped.Add(diagnostic);
                }
            }
            foreach (var pair in grouped)
            {
                byNode[pair.Key] = pair.Value;
            }
        }

        // ── internals ────────────────────────────────────────────────

        private static void ArmPoke(Debounce state, Action deliver) =>
            Schedule(state.DueAt, () =>
            {
                state.Scheduled = false;
                if (Clock() < state.DueAt)
                {
                    // A newer change pushed the quiet window out — re-arm.
                    state.Scheduled = true;
                    ArmPoke(state, deliver);
                    return;
                }
                try
                {
                    deliver();
                }
                catch (Exception exception)
                {
                    // A live-validation failure must never break the
                    // window's own event processing.
                    Debug.LogException(exception);
                }
            });

        // The deferral — the GraphLiveValidation pump's shape: a
        // delayCall pump drains due actions on the editor main thread;
        // no background thread ever touches view or document state.
        private static readonly List<(double dueAt, Action action)> s_due =
            new List<(double, Action)>();
        private static bool s_pumpArmed;

        private static void DefaultSchedule(double dueAt, Action action)
        {
            s_due.Add((dueAt, action));
            if (!s_pumpArmed)
            {
                s_pumpArmed = true;
                EditorApplication.delayCall += Pump;
            }
        }

        private static void Pump()
        {
            var now = Clock();
            for (var i = s_due.Count - 1; i >= 0; i--)
            {
                if (now < s_due[i].dueAt)
                {
                    continue;
                }
                var action = s_due[i].action;
                s_due.RemoveAt(i);
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
            s_pumpArmed = s_due.Count != 0;
            if (s_pumpArmed)
            {
                EditorApplication.delayCall += Pump;
            }
        }

        private static Result<RunPolicyEnvironment>? DefaultPolicyEnvironment() =>
            OpWeaveRunnerHost.Current?.CurrentRunPolicyEnvironment();
    }
}
