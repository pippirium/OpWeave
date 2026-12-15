#nullable enable

// T-W5.1-06 [Edit] production: the legacy lane's SPEC §H9 仕様 10 / §E8
// execution-display state. One window owns one instance; the instance owns
// exactly one tracked Run id, the pair of subscribed delegates needed for
// detach, a node-id → StepState map independent of validation diagnostics,
// and the explicit unknown-node fallback list. Nothing here is document
// content: no state ever enters WorkflowDocument, layout, dirty state,
// canonical bytes, planHash or save output.

using System;
using System.Collections.Generic;
using OpWeave.Core.Persistence;
using OpWeave.Core.Runtime;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The §E8 subscription/filter/state-map helper for one legacy editor
    /// window. The subscription is deliberately same-session in-flight
    /// state, matching the Graph Toolkit lane: a domain reload or window
    /// close detaches rather than reconstructing a stale verdict. A new Run
    /// deliberately replaces the previous Run's tracked state; a terminal
    /// Run unsubscribes while its final node states remain visible.
    /// </summary>
    internal sealed class LegacyExecutionDisplay
    {
        private readonly Func<string, bool> _nodeExists;
        private readonly Dictionary<string, StepState> _stepStates =
            new Dictionary<string, StepState>(StringComparer.Ordinal);
        private readonly List<string> _unknownNodeEvents = new List<string>();
        private IRunEvents? _events;
        private Action<StepStateChanged>? _stepHandler;
        private Action<RunStateChanged>? _runHandler;

        internal LegacyExecutionDisplay(Func<string, bool> nodeExists)
        {
            _nodeExists = nodeExists ??
                throw new ArgumentNullException(nameof(nodeExists));
        }

        /// <summary>The Run the display currently follows; null while none is attached.</summary>
        internal string? RunId { get; private set; }

        /// <summary>The latest state each tracked node id reached, including states whose node is currently unknown to the document.</summary>
        internal IReadOnlyDictionary<string, StepState> StepStates => _stepStates;

        /// <summary>The visible fallback messages for step events no document node claimed.</summary>
        internal IReadOnlyList<string> UnknownNodeEvents => _unknownNodeEvents;

        /// <summary>Raised after a tracked event changes the display state or detaches it.</summary>
        internal event Action? Changed;

        /// <summary>Whether the §E8 channels currently hold this display's handlers.</summary>
        internal bool IsAttached => _events is not null && RunId is not null;

        /// <summary>
        /// Attaches the display to <paramref name="runId"/> over
        /// <paramref name="events"/>: any prior subscription ends and the
        /// prior run's states/fallbacks are deliberately cleared before the
        /// new run's channels are subscribed.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="events"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="runId"/> is empty.</exception>
        internal void Attach(IRunEvents events, string runId)
        {
            if (events is null)
            {
                throw new ArgumentNullException(nameof(events));
            }
            if (string.IsNullOrEmpty(runId))
            {
                throw new ArgumentException(
                    "The Run id must not be null or empty.", nameof(runId));
            }
            Detach();
            _stepStates.Clear();
            _unknownNodeEvents.Clear();
            RunId = runId;
            _events = events;
            _stepHandler = OnStepStateChanged;
            _runHandler = OnRunStateChanged;
            events.StepStateChanged += _stepHandler;
            events.RunStateChanged += _runHandler;
            Changed?.Invoke();
        }

        /// <summary>
        /// Ends the display's §E8 subscription. Idempotent. The node-state
        /// map and unknown-node fallback list intentionally remain: they are
        /// the final visible state of a terminal Run.
        /// </summary>
        internal void Detach()
        {
            if (_events is not null)
            {
                if (_stepHandler is not null)
                {
                    _events.StepStateChanged -= _stepHandler;
                }
                if (_runHandler is not null)
                {
                    _events.RunStateChanged -= _runHandler;
                }
            }
            _events = null;
            _stepHandler = null;
            _runHandler = null;
            RunId = null;
        }

        private void OnStepStateChanged(StepStateChanged change)
        {
            if (!string.Equals(change.RunId, RunId, StringComparison.Ordinal))
            {
                return;
            }
            _stepStates[change.NodeId] = change.State;
            if (!_nodeExists(change.NodeId))
            {
                // No node can carry the pill: the event is still visible in
                // the window's run-status list rather than silently dropped.
                _unknownNodeEvents.Add(
                    "Run " + change.RunId + ": node '" + change.NodeId +
                    "' reached state " + change.State + ".");
            }
            Changed?.Invoke();
        }

        private void OnRunStateChanged(RunStateChanged change)
        {
            if (!string.Equals(change.RunId, RunId, StringComparison.Ordinal))
            {
                return;
            }
            if (change.State is RunState.Succeeded or RunState.Failed or RunState.Cancelled)
            {
                // Terminal: final node states stay visible, the subscription
                // ends, and a later Run starts clean through Attach.
                Detach();
                Changed?.Invoke();
            }
        }
    }
}
