#nullable enable

// T-W5.1-05 [Edit] production: the §H9 仕様 3 Registry-change refresh —
// on a §C3 diff delivered as the §E8 RegistryChanged event, every open
// document window has its port definitions rebuilt from the new
// snapshot and its live validation re-armed, so a node whose Operation
// left the Registry surfaces OW-OP-001 while its parameters, edges and
// position are preserved. Mirrors GraphRegistryRefresh's subscription
// seam and retry pump for the window set the legacy lane owns.

using System;
using System.Collections.Generic;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The SPEC §H9 仕様 3 Registry-change refresh: on a §C3 diff —
    /// delivered as the §E8 <see cref="IRunEvents.RegistryChanged"/>
    /// event — every open <see cref="LegacyWorkflowWindow"/> rebuilds
    /// its port definitions against the new snapshot and re-arms its
    /// live validation, so an Operation that left the Registry shows
    /// OW-OP-001 without touching the document.
    /// </summary>
    /// <remarks>
    /// The subscription starts on <see cref="EditorApplication.delayCall"/>
    /// and keeps retrying on <see cref="EditorApplication.update"/> until
    /// the runner host's event dispatcher exists — [InitializeOnLoad]
    /// order versus the adapter bootstrap is unspecified (the
    /// GraphRegistryRefresh pattern, same §E8 source). A live window is
    /// any loaded <see cref="LegacyWorkflowWindow"/> — EditorWindow has a
    /// tracked set via <see cref="Resources.FindObjectsOfTypeAll{T}"/>.
    /// </remarks>
    [InitializeOnLoad]
    internal static class LegacyRegistryRefresh
    {
        static LegacyRegistryRefresh()
        {
            // delayCall defers past [InitializeOnLoad] ordering; the
            // update pump keeps binding cheap until the host's
            // dispatcher exists.
            EditorApplication.delayCall += () =>
            {
                Subscribe();
                EditorApplication.update += Subscribe;
            };
        }

        /// <summary>
        /// The §E8 dispatcher seam: production resolves the installed
        /// runner host's event surface lazily — a host that failed to
        /// install drops the subscription — and tests bind a dispatcher
        /// of their own.
        /// </summary>
        internal static Func<IRunEvents?> EventsSource =
            () => OpWeaveRunnerHost.Current?.Events;

        /// <summary>
        /// The open-window set seam: production enumerates loaded
        /// windows; tests substitute a fixed list so the refresh runs
        /// without an EditorWindow.
        /// </summary>
        internal static Func<IEnumerable<LegacyWorkflowWindow>> WindowsSource =
            () => Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>();

        private static IRunEvents? s_subscribed;

        /// <summary>Restores the production bindings (test teardown).</summary>
        internal static void ResetRefreshTestState()
        {
            Unsubscribe();
            EventsSource = () => OpWeaveRunnerHost.Current?.Events;
            WindowsSource = () =>
                Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>();
        }

        /// <summary>
        /// Subscribes <see cref="OnRegistryChanged"/> to the resolved
        /// dispatcher, replacing any earlier binding.
        /// </summary>
        internal static void Subscribe()
        {
            var events = EventsSource();
            if (ReferenceEquals(events, s_subscribed))
            {
                return;
            }
            Unsubscribe();
            s_subscribed = events;
            if (events is not null)
            {
                events.RegistryChanged += OnRegistryChanged;
            }
        }

        /// <summary>Drops the current subscription.</summary>
        internal static void Unsubscribe()
        {
            if (s_subscribed is not null)
            {
                s_subscribed.RegistryChanged -= OnRegistryChanged;
                s_subscribed = null;
            }
        }

        /// <summary>
        /// The §H9 仕様 3 refresh entry point — the §E8 event handler and
        /// the seam fixtures drive directly. Every live window is
        /// refreshed; one window's failure is logged and never blocks
        /// the rest.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="changes"/> is null.</exception>
        internal static void OnRegistryChanged(IReadOnlyList<RegistryChange> changes)
        {
            if (changes is null)
            {
                throw new ArgumentNullException(nameof(changes));
            }
            foreach (var window in WindowsSource())
            {
                try
                {
                    window?.RefreshFromRegistry();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
