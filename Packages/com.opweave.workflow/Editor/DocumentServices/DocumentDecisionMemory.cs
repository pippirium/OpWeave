#nullable enable

using System;
using System.Collections.Generic;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// One presentation's remembered §H7.3 decisions, keyed by
    /// <see cref="DocumentSyncEvaluation.DecisionKey"/>'s
    /// "resolved P | presented revision R | output | baseline B": the
    /// session memory a prompt-less (automatic) attempt consults — a
    /// repeated background write with the same key applies the remembered
    /// choice instead of staying refused; a changed file, document or
    /// path produces a different key (SPEC §H7 item 3's revision memory).
    /// It never suppresses a dialog: every explicit path asks anew.
    /// </summary>
    /// <remarks>
    /// The memory is retired per path by <see cref="Forget"/> whenever an
    /// applied action moves that path's sync state: a remembered answer
    /// was made for a world that no longer exists, and a later recurrence
    /// of the identical key — a fresh session may have deserialized a
    /// baseline the pending-persist never carried — is a new request that
    /// must prompt anew.
    /// </remarks>
    internal sealed class DocumentDecisionMemory
    {
        private const int BoundedCount = 512;

        private readonly Dictionary<string, DocumentSyncChoice> _remembered =
            new Dictionary<string, DocumentSyncChoice>(StringComparer.Ordinal);

        /// <summary>The remembered decisions currently held.</summary>
        internal int Count
        {
            get
            {
                lock (_remembered)
                {
                    return _remembered.Count;
                }
            }
        }

        /// <summary>The remembered answer for <paramref name="key"/>, when one exists.</summary>
        internal bool TryRemember(string key, out DocumentSyncChoice choice)
        {
            lock (_remembered)
            {
                return _remembered.TryGetValue(key, out choice!);
            }
        }

        /// <summary>
        /// Records <paramref name="choice"/> under <paramref name="key"/>.
        /// Bounded: a decision whose key no longer recurs is dead weight —
        /// a full map sheds it all rather than growing without limit.
        /// </summary>
        internal void Remember(string key, DocumentSyncChoice choice)
        {
            lock (_remembered)
            {
                if (_remembered.Count >= BoundedCount)
                {
                    _remembered.Clear();
                }
                _remembered[key] = choice;
            }
        }

        /// <summary>
        /// Retires every remembered decision made for a path: an applied
        /// action moved that path's sync state (a publish rewrote the
        /// JSON, a reload or reconcile moved the baseline), so each
        /// remembered answer was made for a world that no longer exists.
        /// A later recurrence of the identical key — a fresh session may
        /// have deserialized a baseline the pending-persist never
        /// carried — is a new request and must prompt anew; a decided
        /// revision asks no second time only while nothing intervened.
        /// Keys begin "resolvedPath |" and '|' is not a legal path
        /// character, so the prefix match is exact.
        /// </summary>
        internal void Forget(string resolvedPath)
        {
            var prefix = resolvedPath + "|";
            lock (_remembered)
            {
                List<string>? stale = null;
                foreach (var key in _remembered.Keys)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        (stale ??= new List<string>()).Add(key);
                    }
                }
                if (stale is null)
                {
                    return;
                }
                foreach (var key in stale)
                {
                    _remembered.Remove(key);
                }
            }
        }

        /// <summary>Drops every remembered decision.</summary>
        internal void Clear()
        {
            lock (_remembered)
            {
                _remembered.Clear();
            }
        }
    }
}
