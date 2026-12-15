#nullable enable

// T-W5.3-24 — the bounded semantic diffs a §H7 conflict prompt presents
// (SPEC §H7 item 3, §0.6 SG-17). When the workflow hands a
// DocumentSyncCheck to a prompt it attaches the baseline-relative diffs
// the dialog needs to answer "what did the file change" (baseline→disk)
// and "what does my graph change" (baseline→the lane's current document
// form), both computed through the T-W5.3-21 WorkflowDocumentDiff
// service so every value reaches the dialog already credential-masked.
// The payload is presentation-only: no consent, merge, write or intent
// consumption happens here, and a race still invalidates exactly on
// PresentedRevision.

using System;
using System.Globalization;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The baseline-relative diffs attached to a presented
    /// <see cref="DocumentSyncCheck"/> for display (T-W5.3-24). Each
    /// direction is independently optional: <see cref="BaselineToDisk"/>
    /// needs the text the check's disk read observed (absent, unreadable
    /// or not-yet-plumbed reads carry none) and
    /// <see cref="BaselineToCurrent"/> needs the lane's own export to
    /// succeed, so either side may be null while the other renders.
    /// </summary>
    internal sealed class DocumentConflictDiff
    {
        internal DocumentConflictDiff(
            DocumentDiffResult? baselineToDisk,
            DocumentDiffResult? baselineToCurrent)
        {
            BaselineToDisk = baselineToDisk;
            BaselineToCurrent = baselineToCurrent;
        }

        /// <summary>
        /// The recorded baseline → the exact on-disk text the check
        /// observed — what an external actor changed since the last
        /// sync. A result whose sides include
        /// <see cref="DocumentDiffSide.Unreadable"/> is carried through
        /// (<see cref="DocumentDiffResult.Compared"/> false) so the
        /// presentation can say honestly that the file could not be
        /// diffed; null when the check observed no text at all.
        /// </summary>
        internal DocumentDiffResult? BaselineToDisk { get; }

        /// <summary>
        /// The recorded baseline → the lane's current document form —
        /// the unsaved edits the lane would publish or lose, computed
        /// from the lane's export over the baseline's non-owned members
        /// so the section shows only what the lane itself changed. Null
        /// when the lane could not produce a document to compare.
        /// </summary>
        internal DocumentDiffResult? BaselineToCurrent { get; }

        /// <summary>
        /// Computes the presentation diffs for a prompt-bound check.
        /// Both directions are best-effort and total: a missing baseline,
        /// absent disk text, a faulting disk-side serialization or
        /// compare, or a failing/thrown lane export degrades one
        /// direction to a partial (or absent) payload and never faults
        /// the prompt — the dialog's unadorned wording remains the
        /// fallback.
        /// </summary>
        internal static DocumentConflictDiff? Build(
            DocumentSyncSurface surface,
            DocumentSyncCheck check,
            WorkflowDocument? baseline)
        {
            if (surface is null)
            {
                throw new ArgumentNullException(nameof(surface));
            }
            if (check is null)
            {
                throw new ArgumentNullException(nameof(check));
            }
            if (baseline is null)
            {
                return null;
            }

            DocumentDiffResult? baselineToDisk = null;
            if (check.DiskText is not null)
            {
                try
                {
                    baselineToDisk =
                        WorkflowDocumentDiff.Compare(
                            WorkflowSerializer.Write(baseline), check.DiskText);
                }
                catch (Exception)
                {
                    // A serialization or compare that throws instead of
                    // reporting an unreadable side must not fault the
                    // conflict prompt: this direction degrades to absent
                    // and the dialog falls back to the unadorned wording.
                }
            }

            DocumentDiffResult? baselineToCurrent = null;
            try
            {
                var export = surface.Export(baseline);
                if (export.Ok && export.Value is not null)
                {
                    baselineToCurrent =
                        WorkflowDocumentDiff.Compare(baseline, export.Value);
                }
            }
            catch (Exception)
            {
                // A lane export that throws instead of reporting Result
                // failure must not fault the conflict prompt: the dialog
                // falls back to the unadorned wording.
            }

            return baselineToDisk is null && baselineToCurrent is null
                ? null
                : new DocumentConflictDiff(baselineToDisk, baselineToCurrent);
        }
    }

    /// <summary>
    /// The bounded, lane-neutral rendering of a
    /// <see cref="DocumentConflictDiff"/> as dialog text. Every value
    /// arrives already masked by the diff service (SPEC §F6
    /// <c>CredentialMask</c>); the renderer only composes kind, path and
    /// a length-capped canonical serialization of the before/after
    /// tokens — it never re-reads the file and never emits a raw JSON
    /// document dump.
    /// </summary>
    internal static class DocumentConflictDiffText
    {
        /// <summary>
        /// The most change lines rendered per direction; the rest fold
        /// into an overflow count so an oversized diff cannot grow the
        /// dialog without bound.
        /// </summary>
        internal const int MaxEntriesPerSection = 8;

        /// <summary>
        /// The longest rendered before/after value (canonical JSON text)
        /// before truncation — long payloads are cut, never elided
        /// whole.
        /// </summary>
        internal const int MaxValueLength = 80;

        /// <summary>
        /// The longest rendered identity path before truncation — a
        /// locator is document-supplied text and just as unbounded as a
        /// value, so it is cut exactly like one; the message then has a
        /// fixed worst-case size a non-scrolling dialog can carry.
        /// </summary>
        internal const int MaxPathLength = 80;

        /// <summary>
        /// Composes the diff section for a presented check: one headed
        /// block per available direction (lane supplies the headers so
        /// the wording names that lane's subject), joined in disk-then-
        /// lane order. Null when no direction can render.
        /// </summary>
        internal static string? Format(
            DocumentConflictDiff? diff,
            string baselineToDiskHeader,
            string baselineToCurrentHeader)
        {
            if (diff is null)
            {
                return null;
            }
            var disk = RenderSection(diff.BaselineToDisk, baselineToDiskHeader);
            var current = RenderSection(diff.BaselineToCurrent, baselineToCurrentHeader);
            if (disk is null)
            {
                return current;
            }
            return current is null ? disk : disk + "\n\n" + current;
        }

        private static string? RenderSection(
            DocumentDiffResult? result, string header)
        {
            if (result is null)
            {
                return null;
            }
            var sb = new StringBuilder(header);
            if (!result.Compared)
            {
                sb.Append("\n  ")
                    .Append("(the content could not be compared as a workflow document)");
                return sb.ToString();
            }
            if (result.Changes.Count == 0)
            {
                sb.Append("\n  ")
                    .Append("(no member-level differences were classified)");
                return sb.ToString();
            }
            var shown = Math.Min(result.Changes.Count, MaxEntriesPerSection);
            for (var i = 0; i < shown; i++)
            {
                sb.Append("\n  ").Append(RenderChange(result.Changes[i]));
            }
            if (result.Changes.Count > shown)
            {
                sb.Append("\n  … and ")
                    .Append((result.Changes.Count - shown).ToString(
                        CultureInfo.InvariantCulture))
                    .Append(" more");
            }
            return sb.ToString();
        }

        /// <summary>
        /// One line per change: kind, the masked and capped identity
        /// path and — where the entry carries masked values — the capped
        /// before/after pair, a side the member is missing from reading
        /// <c>(none)</c>. At most
        /// <c>7 + 1 + MaxPathLength + 2 + MaxValueLength + 4 +
        /// MaxValueLength</c> characters (254 with the current caps); a
        /// member-presence line names two state words of at most 8
        /// characters and stays shorter.
        /// </summary>
        internal static string RenderChange(DocumentChange change)
        {
            var kind = WorkflowDocumentDiff.KindName(change.Kind);
            // Defense in depth: element labels arrive masked, but a member
            // name is document text the path carries as written.
            var path = ShortText(
                EscapeControlText(CredentialMask.MaskText(change.Path)));
            if (change.Category == DocumentChangeCategory.MemberPresence)
            {
                // The values are state names, not content: the line reads
                // as a presence transition, never as a string change.
                return kind + " presence of " + path + ": " +
                    (string?)change.From + " -> " + (string?)change.To;
            }
            var line = kind + " " + path;
            switch (change.Kind)
            {
                case DocumentChangeKind.Changed:
                    return line + ": " + ShortValue(change.From) + " -> " +
                        ShortValue(change.To);
                case DocumentChangeKind.Added when change.To is not null:
                    return line + ": " + ShortValue(change.To);
                case DocumentChangeKind.Removed when change.From is not null:
                    return line + ": " + ShortValue(change.From);
                default:
                    return line;
            }
        }

        // A change value rendered at dialog scale: canonical JSON (the
        // already-masked token), cut at MaxValueLength so a large object
        // or long string cannot unbound the message. A tracked member
        // written on one side only changes against no value at all.
        private static string ShortValue(Newtonsoft.Json.Linq.JToken? token) =>
            token is null
                ? "(none)"
                : Truncate(
                    EscapeControlText(
                        CredentialMask.MaskText(CanonicalJson.Serialize(token))),
                    MaxValueLength);

        // A document-supplied locator is as unbounded as a value: the
        // same cut-and-ellipsis rendering keeps a pathological member
        // name from unbounding the dialog line.
        private static string ShortText(string text) => Truncate(text, MaxPathLength);

        internal static string EscapeControlText(string text)
        {
            var escaped = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                switch (c)
                {
                    case '\b': escaped.Append("\\b"); break;
                    case '\t': escaped.Append("\\t"); break;
                    case '\n': escaped.Append("\\n"); break;
                    case '\f': escaped.Append("\\f"); break;
                    case '\r': escaped.Append("\\r"); break;
                    default:
                        if (char.IsControl(c) || c == '\u2028' || c == '\u2029')
                        {
                            escaped.Append("\\u").Append(
                                ((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            escaped.Append(c);
                        }
                        break;
                }
            }
            return escaped.ToString();
        }

        // Cuts to at most max characters ending in "…"; a cut that would
        // split a UTF-16 surrogate pair steps back one char so no lone
        // half reaches the dialog.
        private static string Truncate(string text, int max)
        {
            if (text.Length <= max)
            {
                return text;
            }
            var cut = max - 1;
            if (char.IsSurrogatePair(text[cut - 1], text[cut]))
            {
                cut--;
            }
            return text.Substring(0, cut) + "…";
        }
    }
}
