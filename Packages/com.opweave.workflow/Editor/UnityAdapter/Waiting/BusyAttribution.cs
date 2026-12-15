#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// The ternary compile/import attribution of SPEC §G4 (the
    /// 2026-11-27 owner decision, REC-03): whether an in-progress
    /// compile or import busy period was triggered by an OpWeave node —
    /// <b>owned</b> (provably OpWeave-caused), <b>external</b> (provably
    /// not) or <b>unknown</b> (neither provable). The RunLoop reads the
    /// answer through its existing <c>opWeaveInitiatedBusy</c> seam: an
    /// owned busy period keeps the Run Running while the affected step
    /// waits, external and unknown are fail-closed — the Run suspends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The causality token.</b> Each record a compile/import-affecting
    /// Operation opens <i>before</i> triggering carries the fields the
    /// contract names: the attribution generation (monotonic per Editor
    /// session), Run id, step and attempt, Operation id and version, the
    /// triggering kind, the Editor session id, the creating domain
    /// generation and — for the UPM waits — the Unity request identity
    /// the same-domain judgement tracks. The record is internal state
    /// only: it never appears in the WF/Plan/Journal persistent forms or
    /// any public API.
    /// </para>
    /// <para>
    /// <b>Fail closed, never heuristic.</b> Timing overlap, Console text
    /// and path substring checks never upgrade a record — only the causal
    /// links below mark a busy period owned. A busy flag whose cause no
    /// open record can explain, an open record whose window was polluted
    /// by an unattributable cause (<see cref="Record.Degraded"/>), and the
    /// absence of any record all refuse owned.
    /// </para>
    /// <para>
    /// <b>Causal links.</b> The links this tracker can prove are the ones
    /// Unity itself reports back: a <c>compilationStarted</c> cycle an
    /// open compile-expecting record was already waiting for
    /// (<see cref="Record.SawCompile"/>) and whose causal precondition
    /// holds — the compile request the record's own step issued, the UPM
    /// request's reported Success or the record's own covered paths
    /// observed imported — the postprocessor batch whose every reported
    /// path belongs to an open record's covered set (plus
    /// <c>Packages/manifest.json</c>, <c>Packages/packages-lock.json</c>
    /// and strict containment in the resolved package's own folder for a
    /// package record) and the UPM Request slot the package condition
    /// attaches. Anything else — a compile cycle whose precondition no
    /// record meets, a reported path outside every covered set — degrades
    /// the window to unknown because the causes can no longer be
    /// separated.
    /// </para>
    /// <para>
    /// <b>Lifecycle.</b> Records are bounded, nested windows form a
    /// generation chain (a new record never erases an open one and each
    /// completes independently), and the end of every wait — terminal
    /// condition verdict, <c>EndWait</c>, a cancelled or failed step or a
    /// terminal Run — closes them. A script-write record outlives its
    /// Immediate step deliberately: the induced compile is still to come,
    /// and the first observed compile cycle completes the record. A
    /// package record outlives its step the same way once the UPM
    /// request reported Success — the induced compile may still be
    /// queued — and closes on that compile's completion or when the
    /// registered-package change settles without one. Its last causal
    /// boundary is the Run itself moving on: the window expires — the
    /// SPEC §G4 <c>expired</c> terminal state — the moment the Run binds
    /// a different step while the induced compile was never observed,
    /// because a cycle that only starts after the Run left the step can
    /// no longer be proven the resolve's own. An expired record still
    /// answers the coverage question for its resolve's straggler
    /// postprocessor batches, but it credits no compile and covers no
    /// busy flag. Every mutation is
    /// mirrored to <see cref="SessionState"/> so a domain reload keeps
    /// the open windows; an Editor restart takes the whole slot with it
    /// — the post-restart domain restores nothing, so the verdict is the
    /// no-open-window <see cref="Verdict.External"/> answer: never owned,
    /// never guessed success.
    /// </para>
    /// <para>
    /// Nothing here throws into a Unity event callback or the run loop:
    /// the production seams wrap their calls, and the evaluation itself
    /// is total.
    /// </para>
    /// </remarks>
    internal static class BusyAttribution
    {
        /// <summary>The triggering kinds the SPEC §G4 contract enumerates.</summary>
        internal enum Kind
        {
            /// <summary>A <c>RequestScriptCompilation</c> wait.</summary>
            ScriptCompile,
            /// <summary>A UPM add whose resolve compiles and imports.</summary>
            PackageAdd,
            /// <summary>A UPM remove whose resolve compiles and imports.</summary>
            PackageRemove,
            /// <summary>An <c>AssetDatabase.ImportAsset</c> wait.</summary>
            AssetImport,
            /// <summary>A written <c>.cs</c> file whose import induces a compile.</summary>
            ScriptWrite,
        }

        /// <summary>The SPEC §G4 three-valued answer.</summary>
        internal enum Verdict
        {
            /// <summary>Every busy flag is explained by an open record.</summary>
            Owned,
            /// <summary>No open record exists — provably not OpWeave-caused.</summary>
            External,
            /// <summary>Neither owned nor external is provable.</summary>
            Unknown,
        }

        /// <summary>The bound on concurrently open attribution windows.</summary>
        internal const int Capacity = 16;

        /// <summary>
        /// The SessionState slots — the open records' durable mirror and the
        /// per-session attribution generation counter. Both die with the
        /// Editor session, exactly like every other §G4 slot.
        /// </summary>
        private const string SessionKey = "OpWeave.BusyAttribution.records";
        private const string GenerationKey = "OpWeave.BusyAttribution.generation";

        /// <summary>
        /// The two <c>Packages/</c> paths a UPM resolve provably rewrites:
        /// the manifest and its lock file. Everything else under
        /// <c>Packages/</c> is covered only by strict containment in the
        /// resolved package's own folder (<see cref="Record.PackageFolder"/>)
        /// — a path-prefix acceptance would attribute an external package
        /// change inside the window, which the contract forbids.
        /// </summary>
        private const string PackageManifestPath = "Packages/manifest.json";
        private const string PackageLockPath = "Packages/packages-lock.json";
        private const string PackageRoot = "Packages/";

        /// <summary>
        /// The import kinds a write/import trigger induces a compile through
        /// — used both for an asset-import record's compile expectation and
        /// for the uncovered-path judgement.
        /// </summary>
        private static readonly string[] CompileInducingExtensions =
            { ".cs", ".asmdef", ".asmref", ".rsp", ".dll" };

        private static readonly List<Record> s_records = new List<Record>(Capacity);

        // The ambient in-flight step binding, rebound on every context
        // build — the same pattern the step-bound captures use. A null run
        // id means "outside any Run": Begin becomes a no-op, because a
        // record no (Run, step) boundary can close would only leak.
        private static string? s_boundRunId;
        private static int s_boundStep = -1;
        private static int s_boundAttempt;
        private static string? s_boundOperationId;
        private static int s_boundOperationVersion;

        /// <summary>
        /// One open attribution window — the §G4 causality token. All fields
        /// are set at <see cref="Begin"/> time; only the request identity
        /// (attached after the UPM request issues), the observed-compile
        /// flag and the degradation flag change afterwards.
        /// </summary>
        internal sealed class Record
        {
            /// <summary>The per-session monotone attribution generation.</summary>
            internal long Generation { get; }
            /// <summary>The Run the triggering step belongs to.</summary>
            internal string RunId { get; }
            /// <summary>The step index inside that Run's Plan.</summary>
            internal int Step { get; }
            /// <summary>The attempt the trigger ran under.</summary>
            internal int Attempt { get; }
            /// <summary>The triggering Operation's id.</summary>
            internal string? OperationId { get; }
            /// <summary>The triggering Operation's version.</summary>
            internal int OperationVersion { get; }
            /// <summary>The triggering kind.</summary>
            internal Kind TriggerKind { get; }
            /// <summary>The Editor session the record was created in.</summary>
            internal string EditorSessionId { get; }
            /// <summary>The domain generation at creation.</summary>
            internal int DomainGeneration { get; }
            /// <summary>The tracked UPM Request slot, where Unity exposes one.</summary>
            internal int? RequestSlot { get; set; }
            /// <summary>The domain generation stamp the slot was minted under.</summary>
            internal string? RequestDomain { get; set; }
            /// <summary>The compile cycle the window predicted was observed starting.</summary>
            internal bool SawCompile { get; set; }
            /// <summary>
            /// The write/import record's own covered paths were observed in
            /// an <c>OnPostprocessAllAssets</c> batch — the causal
            /// precondition such a record must meet before a compile cycle
            /// can be attributed to it.
            /// </summary>
            internal bool SawOwnImport { get; set; }
            /// <summary>
            /// The package record's UPM request reported Success — the
            /// causal precondition a package window must meet before a
            /// compile cycle can be attributed to it (a compile seen
            /// before that is a cause the record cannot explain).
            /// </summary>
            internal bool RequestSucceeded { get; set; }
            /// <summary>
            /// The resolved package's own folder under <c>Packages/</c>
            /// (normalized, no trailing slash) — the only package payload
            /// containment the coverage judgement accepts; null while the
            /// resolved name is unknown (a Git add before its Result).
            /// </summary>
            internal string? PackageFolder { get; set; }
            /// <summary>
            /// An external cause inside the window could no longer be
            /// separated — the window's attribution is unknown for the rest
            /// of its life.
            /// </summary>
            internal bool Degraded { get; set; }
            /// <summary>
            /// The post-success package window's terminal boundary: the
            /// Run bound a different step before the induced compile was
            /// ever observed (the SPEC §G4 <c>expired</c> state). From
            /// here on a starting cycle is a cause the window can no
            /// longer claim — its resolve's tail provably ended — and
            /// the window covers no busy flag; only its covered paths
            /// still explain the resolve's straggler batches.
            /// </summary>
            internal bool Expired { get; set; }
            /// <summary>
            /// The asset paths this record's trigger may legitimately
            /// produce in an <c>OnPostprocessAllAssets</c> batch (normalized
            /// '/' form).
            /// </summary>
            internal IReadOnlyList<string> CoveredPaths { get; }
            /// <summary>
            /// Whether the trigger induces a compile — every kind but an
            /// asset import whose covered paths carry no compile-inducing
            /// extension.
            /// </summary>
            internal bool ExpectsCompile { get; }

            internal Record(
                long generation, string runId, int step, int attempt,
                string? operationId, int operationVersion, Kind kind,
                string editorSessionId, int domainGeneration,
                IReadOnlyList<string> coveredPaths, bool expectsCompile)
            {
                Generation = generation;
                RunId = runId;
                Step = step;
                Attempt = attempt;
                OperationId = operationId;
                OperationVersion = operationVersion;
                TriggerKind = kind;
                EditorSessionId = editorSessionId;
                DomainGeneration = domainGeneration;
                CoveredPaths = coveredPaths;
                ExpectsCompile = expectsCompile;
            }
        }

        /// <summary>
        /// The open attribution windows — the test seam over the record
        /// table (records are mutable domain state; callers read, never
        /// write).
        /// </summary>
        internal static IReadOnlyList<Record> OpenRecords => s_records;

        /// <summary>
        /// Binds the ambient (Run, step, attempt, Operation) identity the
        /// next <see cref="Begin"/> records — invoked by the step-context
        /// factory on every context build, like the captures'
        /// <c>BindStepLog</c>. A null <paramref name="runId"/> means the
        /// context belongs to no Run: later <see cref="Begin"/> calls
        /// no-op rather than opening a record no step boundary closes.
        /// Binding a different step of a Run is also the last causal
        /// boundary of that Run's post-success package windows: one that
        /// never observed its induced compile expires — a cycle that
        /// starts only after the Run moved on can no longer be proven
        /// the resolve's own, so the window credits and covers nothing
        /// further (its covered paths still explain straggler batches).
        /// </summary>
        internal static void BindStep(
            string? runId, int stepIndex, int attempt,
            string? operationId, int operationVersion)
        {
            var expired = false;
            for (var i = 0; i < s_records.Count; i++)
            {
                var record = s_records[i];
                if (!record.Expired && !record.SawCompile &&
                    record.RequestSucceeded &&
                    (record.TriggerKind == Kind.PackageAdd ||
                        record.TriggerKind == Kind.PackageRemove) &&
                    record.Step != stepIndex &&
                    string.Equals(record.RunId, runId, StringComparison.Ordinal))
                {
                    record.Expired = true;
                    expired = true;
                }
            }
            s_boundRunId = runId;
            s_boundStep = stepIndex;
            s_boundAttempt = attempt;
            s_boundOperationId = operationId;
            s_boundOperationVersion = operationVersion;
            if (expired)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// Opens an attribution window for the trigger an Operation is
        /// about to issue — called before the side effect so the busy
        /// period it starts is attributable from its first edge. A
        /// generation-chain rule: the new record never erases an open one
        /// (nested triggers complete independently), and the bound list
        /// drops the oldest window past <see cref="Capacity"/> — a dropped
        /// record can only fail closed.
        /// </summary>
        /// <returns>The record's attribution generation, -1 when unbound.</returns>
        internal static long Begin(
            Kind kind, IReadOnlyList<string>? coveredPaths = null,
            string? packageName = null)
        {
            var runId = s_boundRunId;
            if (runId is null)
            {
                return -1;
            }
            var paths = coveredPaths is null
                ? new List<string>(0)
                : new List<string>(coveredPaths.Count);
            if (coveredPaths is not null)
            {
                for (var i = 0; i < coveredPaths.Count; i++)
                {
                    paths.Add(NormalizePath(coveredPaths[i]));
                }
            }
            var expectsCompile = kind != Kind.AssetImport || AnyCodePath(paths);
            while (s_records.Count >= Capacity)
            {
                s_records.RemoveAt(0);
            }
            var generation = NextGeneration();
            var record = new Record(
                generation, runId, s_boundStep, s_boundAttempt,
                s_boundOperationId, s_boundOperationVersion, kind,
                EditorSessionId.GetOrCreate(), DomainReloadCounter.Current,
                paths, expectsCompile)
            {
                PackageFolder = PackageFolderOf(kind, packageName),
            };
            s_records.Add(record);
            WriteStored();
            return generation;
        }

        /// <summary>
        /// Attaches the same-domain UPM request identity to the bound
        /// step's open package window — called by
        /// <see cref="PackageResolvedCondition.InitialToken(string, bool, UnityEditor.PackageManager.Requests.Request)"/>
        /// right after the request issues. When no package window is open
        /// for the bound step — a custom Operation that never ran
        /// <see cref="Begin"/> — the record is opened here instead, so the
        /// approved wait lifecycle still gets attribution.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// <paramref name="kind"/> is not a package kind.
        /// </exception>
        internal static void AttachRequest(
            Kind kind, int requestSlot, string requestDomain,
            string? packageName = null)
        {
            if (kind != Kind.PackageAdd && kind != Kind.PackageRemove)
            {
                throw new ArgumentException(
                    "Only a package attribution record carries a UPM request identity.",
                    nameof(kind));
            }
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                var record = s_records[i];
                if ((record.TriggerKind == Kind.PackageAdd ||
                        record.TriggerKind == Kind.PackageRemove) &&
                    MatchesBound(record))
                {
                    record.RequestSlot = requestSlot;
                    record.RequestDomain = requestDomain;
                    record.PackageFolder ??= PackageFolderOf(kind, packageName);
                    WriteStored();
                    return;
                }
            }
            var generation = Begin(kind, packageName: packageName);
            if (generation < 0)
            {
                return;
            }
            var created = s_records[s_records.Count - 1];
            created.RequestSlot = requestSlot;
            created.RequestDomain = requestDomain;
            WriteStored();
        }

        /// <summary>
        /// The request verdict the §G4 causal link waits on: the bound
        /// step's open package records learn that their UPM request
        /// reported Success — the precondition a compile cycle must meet
        /// before it can be attributed to the resolve — and, where the
        /// verdict carried a resolved name, the package's own folder the
        /// coverage judgement accepts. The window stays open past the
        /// step's success: the induced compile may still be queued
        /// (Unity flips <c>IsCompleted</c> before the payload's compile
        /// and domain reload), so it closes on that compile's
        /// <see cref="OnCompileFinished"/> or on
        /// <see cref="OnPackageRegistrationSettled"/> when no compile was
        /// induced.
        /// </summary>
        internal static void OnRequestSucceeded(string? resolvedName)
        {
            var folder = resolvedName is null
                ? null
                : PackageRoot + NormalizePath(resolvedName);
            var changed = false;
            for (var i = 0; i < s_records.Count; i++)
            {
                var record = s_records[i];
                if ((record.TriggerKind == Kind.PackageAdd ||
                        record.TriggerKind == Kind.PackageRemove) &&
                    MatchesBound(record))
                {
                    if (!record.RequestSucceeded)
                    {
                        record.RequestSucceeded = true;
                        changed = true;
                    }
                    if (folder is not null && record.PackageFolder is null)
                    {
                        record.PackageFolder = folder;
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The <see cref="Events.registeredPackages"/> link: UPM reports
        /// the registered-package change settled, so a package window
        /// whose request succeeded without inducing a compile (a
        /// scriptless payload) closes here — it can no longer explain
        /// the busy that follows. A degraded window stays open: its
        /// unknown verdict is terminal for the window's life and the
        /// settle is not evidence the unseparable cause left.
        /// </summary>
        internal static void OnPackageRegistrationSettled()
        {
            var removed = false;
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                var record = s_records[i];
                if ((record.TriggerKind == Kind.PackageAdd ||
                        record.TriggerKind == Kind.PackageRemove) &&
                    record.RequestSucceeded && !record.Degraded)
                {
                    s_records.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The wait-end boundary of the bound step's attribution windows:
        /// every open record the step owns closes — the completion path
        /// the wait conditions' terminal verdicts and <c>EndWait</c> calls
        /// ride, so a custom Operation's wait ends attribution the same
        /// way the standard Operations' does. Closing removes the record:
        /// its terminal state is the close itself, so no window outlives
        /// the wait that owns it.
        /// </summary>
        internal static void EndForBoundStep()
        {
            var removed = false;
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                if (MatchesBound(s_records[i]))
                {
                    s_records.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The step-end boundary driven by the Run's §E8 event: a failed,
        /// cancelled, skipped or NeedsReview step loses every window it
        /// owned (<paramref name="succeeded"/> false), while a succeeded
        /// step closes all but a <see cref="Kind.ScriptWrite"/> record and
        /// a package record whose request already reported Success —
        /// either trigger's induced compile is legitimately still to
        /// come (the package window's remaining life is bounded by the
        /// next step's bind, the registration settle and the Run's end:
        /// <see cref="Record.Expired"/>). The ambient step binding ends
        /// with the step it names, so
        /// a later context-free <c>InitialToken</c> cannot open a record
        /// for a step that no longer exists.
        /// </summary>
        internal static void OnStepEnded(string runId, int stepIndex, bool succeeded)
        {
            if (string.Equals(s_boundRunId, runId, StringComparison.Ordinal) &&
                s_boundStep == stepIndex)
            {
                Unbind();
            }
            var removed = false;
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                var record = s_records[i];
                if (!string.Equals(record.RunId, runId, StringComparison.Ordinal) ||
                    record.Step != stepIndex)
                {
                    continue;
                }
                if (succeeded &&
                    (record.TriggerKind == Kind.ScriptWrite ||
                     record.RequestSucceeded))
                {
                    continue;
                }
                s_records.RemoveAt(i);
                removed = true;
            }
            if (removed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The Run-terminal boundary of SPEC §G4 ("Run 終端でクリアする"):
        /// every window the ended Run opened is dropped — Suspended and
        /// NeedsReview keep theirs, since a resumed or review-continued
        /// step owns the same trigger it started. The ambient binding
        /// ends with the Run it names: a context-free <c>InitialToken</c>
        /// after the Run's end must open nothing.
        /// </summary>
        internal static void OnRunEnded(string runId)
        {
            if (string.Equals(s_boundRunId, runId, StringComparison.Ordinal))
            {
                Unbind();
            }
            var removed = false;
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                if (string.Equals(s_records[i].RunId, runId, StringComparison.Ordinal))
                {
                    s_records.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The <see cref="CompilationPipeline.compilationStarted"/> link:
        /// the first cycle an open compile-expecting window observes is
        /// the one its trigger induced — but only once the record's
        /// causal precondition holds (a script write or import must have
        /// observed its own covered paths imported first; a package
        /// window must have seen its UPM request report Success; a
        /// compile request needs no further link, its own step issued
        /// it). A cycle arriving before the precondition is an external
        /// cause inside the window, and every other open record degrades:
        /// a compile cycle it cannot explain is an external cause inside
        /// its window — inseparable, never attributed (the "その起動に
        /// よって必ず生じる compile/import を Unity が報告した" column,
        /// never timing).
        /// </summary>
        internal static void OnCompileStarted()
        {
            var changed = false;
            for (var i = 0; i < s_records.Count; i++)
            {
                var record = s_records[i];
                if (record.ExpectsCompile && !record.SawCompile &&
                    CompileAcceptable(record))
                {
                    record.SawCompile = true;
                }
                else
                {
                    record.Degraded = true;
                }
                changed = true;
            }
            if (changed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The <see cref="CompilationPipeline.compilationFinished"/> link:
        /// a script-write or package window — whose step already
        /// succeeded — closes when the compile cycle it predicted
        /// completes. A finished cycle the record never saw start was
        /// already in flight when it opened and is not its induced
        /// compile.
        /// </summary>
        internal static void OnCompileFinished()
        {
            var removed = false;
            for (var i = s_records.Count - 1; i >= 0; i--)
            {
                var record = s_records[i];
                if (record.TriggerKind != Kind.ScriptCompile &&
                    record.TriggerKind != Kind.AssetImport &&
                    record.SawCompile)
                {
                    s_records.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The <c>OnPostprocessAllAssets</c> link: a batch whose every
        /// reported path is covered — an open record's covered set, or
        /// the exact manifest/lock-file paths and the resolved package's
        /// own folder while a package record is open — is evidence for
        /// the records those paths belong to (a write/import window
        /// learns its own import happened: <see cref="Record.SawOwnImport"/>).
        /// Any reported path outside the covered sets is an
        /// import or deletion the open windows cannot explain, and because
        /// the causes can no longer be separated every open window
        /// degrades to unknown (SPEC §G4 "外部の compile/import が帰属
        /// ウィンドウ内に割り込み").
        /// </summary>
        internal static void OnAssetChanges(
            string[] importedAssets, string[] deletedAssets,
            string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (s_records.Count == 0)
            {
                return;
            }
            var uncovered =
                AnyUncovered(importedAssets) ||
                AnyUncovered(deletedAssets) ||
                AnyUncovered(movedAssets) ||
                AnyUncovered(movedFromAssetPaths);
            if (uncovered)
            {
                for (var i = 0; i < s_records.Count; i++)
                {
                    s_records[i].Degraded = true;
                }
                WriteStored();
                return;
            }
            // The batch is fully attributable — a write/import window whose
            // own covered paths were reported now meets its compile
            // precondition (the write's file provably reached the importer).
            var changed = false;
            changed |= MarkOwnImports(importedAssets);
            changed |= MarkOwnImports(movedAssets);
            changed |= MarkOwnImports(movedFromAssetPaths);
            if (changed)
            {
                WriteStored();
            }
        }

        /// <summary>
        /// The SPEC §G4 verdict for the busy flags
        /// <paramref name="isCompiling"/>/<paramref name="isUpdating"/>
        /// describe: <see cref="Verdict.Owned"/> only when every raised
        /// flag is explained by an open, non-degraded record that expects
        /// that kind of busy; <see cref="Verdict.External"/> when no window
        /// is open at all — a busy period with no outstanding OpWeave
        /// trigger is provably not OpWeave-caused; otherwise
        /// <see cref="Verdict.Unknown"/>.
        /// </summary>
        internal static Verdict Evaluate(bool isCompiling, bool isUpdating)
        {
            if (s_records.Count == 0)
            {
                return Verdict.External;
            }
            var coversCompile = false;
            var coversImport = false;
            for (var i = 0; i < s_records.Count; i++)
            {
                var record = s_records[i];
                if (record.Degraded)
                {
                    return Verdict.Unknown;
                }
                // A raised compiling flag is covered only by a record that
                // already observed its induced cycle start: a compile
                // running while no record SawCompile is a cause the
                // windows cannot explain — the flag-level twin of the
                // <see cref="OnCompileStarted"/> precondition.
                coversCompile |= record.ExpectsCompile && record.SawCompile;
                // Every live trigger kind produces import activity of its
                // own — a post-compile refresh, a resolve payload, the
                // imported file itself — but only while the window's own
                // causal tail is open: an expired package window covers
                // an updating flag no more than it credits a compile.
                coversImport |= !record.Expired;
            }
            if ((isCompiling && !coversCompile) || (isUpdating && !coversImport))
            {
                return Verdict.Unknown;
            }
            return Verdict.Owned;
        }

        /// <summary>
        /// The answer the RunLoop's <c>opWeaveInitiatedBusy</c> seam
        /// reads: the live busy flags evaluated through <see cref="Evaluate"/>.
        /// </summary>
        internal static bool IsOwnedBusy() => IsOwnedBusy(
            EditorApplication.isCompiling, EditorApplication.isUpdating);

        /// <summary>
        /// The seam answer over explicit flags — the form the host and the
        /// tests drive: false when the Editor is not busy at all.
        /// </summary>
        internal static bool IsOwnedBusy(bool isCompiling, bool isUpdating) =>
            (isCompiling || isUpdating) &&
            Evaluate(isCompiling, isUpdating) == Verdict.Owned;

        /// <summary>
        /// The test seam for the reload half of the persistence — mirrors
        /// the captures' pattern: a real domain reload drops the mirror and
        /// the ambient binding, then the install hook's restore re-reads the
        /// persisted windows.
        /// </summary>
        internal static void SimulateDomainReload()
        {
            s_records.Clear();
            Unbind();
            Restore();
        }

        /// <summary>
        /// Drops every record and the persisted slots (the test seam — the
        /// full reset an Editor restart is).
        /// </summary>
        internal static void Clear()
        {
            s_records.Clear();
            Unbind();
            SessionState.EraseString(SessionKey);
            SessionState.EraseString(GenerationKey);
        }

        [InitializeOnLoadMethod]
        private static void Install()
        {
            Restore();
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            Events.registeredPackages += OnRegisteredPackages;
        }

        // The reload restore: the mirror died with the old domain; the
        // persisted windows come back from SessionState — same-domain
        // request identity is never claimed for them (the contract: after
        // a reload only each Wait condition's durable evidence judges).
        private static void Restore() => ReadStored(s_records);

        private static bool MatchesBound(Record record) =>
            s_boundRunId is not null &&
            string.Equals(record.RunId, s_boundRunId, StringComparison.Ordinal) &&
            record.Step == s_boundStep;

        private static long NextGeneration()
        {
            var raw = SessionState.GetString(GenerationKey, "0");
            var generation =
                long.TryParse(
                    raw, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed)
                    ? parsed + 1L
                    : 1L;
            SessionState.SetString(GenerationKey, generation.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            return generation;
        }

        private static bool AnyUncovered(string[]? paths)
        {
            if (paths is null)
            {
                return false;
            }
            for (var i = 0; i < paths.Length; i++)
            {
                if (!Covered(NormalizePath(paths[i])))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool Covered(string normalizedPath)
        {
            for (var i = 0; i < s_records.Count; i++)
            {
                if (RecordCovers(s_records[i], normalizedPath))
                {
                    return true;
                }
            }
            return false;
        }

        // The paths one record may legitimately produce in a batch: its
        // own covered set, plus — for a package record — the two files
        // the resolve provably rewrites and strict containment in the
        // resolved package's own folder when it is known. A bare
        // "Packages/" prefix is never covered: an external package
        // change inside the window must degrade, not be absorbed.
        private static bool RecordCovers(Record record, string normalizedPath)
        {
            var covered = record.CoveredPaths;
            for (var j = 0; j < covered.Count; j++)
            {
                if (string.Equals(
                        covered[j], normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (record.TriggerKind == Kind.PackageAdd ||
                record.TriggerKind == Kind.PackageRemove)
            {
                if (string.Equals(
                        normalizedPath, PackageManifestPath,
                        StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        normalizedPath, PackageLockPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (record.PackageFolder is { } folder &&
                    (string.Equals(
                        normalizedPath, folder, StringComparison.OrdinalIgnoreCase) ||
                     normalizedPath.StartsWith(
                        folder + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        // The covered-batch evidence a write/import window needs before a
        // compile can be attributed to it: one of its own declared covered
        // paths reported imported or moved.
        private static bool MarkOwnImports(string[]? paths)
        {
            if (paths is null)
            {
                return false;
            }
            var changed = false;
            for (var i = 0; i < paths.Length; i++)
            {
                var path = NormalizePath(paths[i]);
                for (var j = 0; j < s_records.Count; j++)
                {
                    var record = s_records[j];
                    if (record.SawOwnImport)
                    {
                        continue;
                    }
                    var covered = record.CoveredPaths;
                    for (var k = 0; k < covered.Count; k++)
                    {
                        if (string.Equals(
                                covered[k], path, StringComparison.OrdinalIgnoreCase))
                        {
                            record.SawOwnImport = true;
                            changed = true;
                            break;
                        }
                    }
                }
            }
            return changed;
        }

        // The causal precondition a compile-expecting record must meet
        // before a compile cycle can be attributed to it — temporal
        // overlap alone is never attribution (the 2026-11-27 decision
        // record §2/§6).
        private static bool CompileAcceptable(Record record)
        {
            if (record.Expired)
            {
                // The Run already bound a different step while no induced
                // compile had been observed — a cycle starting now can no
                // longer be the resolve's own (the window's causal tail
                // ended with the step boundary).
                return false;
            }
            switch (record.TriggerKind)
            {
                case Kind.ScriptCompile:
                    // The record's own step issued the compile request
                    // inside the window the record opened — the request
                    // is itself the causal link.
                    return true;
                case Kind.PackageAdd:
                case Kind.PackageRemove:
                    // Only a UPM request that reported Success induces
                    // the resolve's compile — a cycle seen before that
                    // is external to the window.
                    return record.RequestSucceeded;
                default:
                    // A script write or asset import induces its compile
                    // only through the import of its own paths — the
                    // batch must have provably carried them.
                    return record.SawOwnImport;
            }
        }

        private static string? PackageFolderOf(Kind kind, string? packageName) =>
            packageName is not null &&
            (kind == Kind.PackageAdd || kind == Kind.PackageRemove)
                ? PackageRoot + NormalizePath(packageName)
                : null;

        // The ambient step binding dies with the step or Run it named —
        // called by the step/run-end boundaries and the reload/restart
        // resets so no context-free InitialToken can open a record for a
        // step that no longer exists.
        private static void Unbind()
        {
            s_boundRunId = null;
            s_boundStep = -1;
            s_boundAttempt = 0;
            s_boundOperationId = null;
            s_boundOperationVersion = 0;
        }

        private static bool AnyCodePath(IReadOnlyList<string> paths)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                for (var j = 0; j < CompileInducingExtensions.Length; j++)
                {
                    if (paths[i].EndsWith(
                            CompileInducingExtensions[j], StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static string NormalizePath(string path) =>
            path?.Replace('\\', '/').TrimEnd('/') ?? string.Empty;

        private static void WriteStored()
        {
            var stored = new JArray();
            for (var i = 0; i < s_records.Count; i++)
            {
                var record = s_records[i];
                var entry = new JObject
                {
                    ["generation"] = record.Generation,
                    ["runId"] = record.RunId,
                    ["step"] = record.Step,
                    ["attempt"] = record.Attempt,
                    ["operationVersion"] = record.OperationVersion,
                    ["kind"] = record.TriggerKind.ToString(),
                    ["sessionId"] = record.EditorSessionId,
                    ["domainGeneration"] = record.DomainGeneration,
                    ["degraded"] = record.Degraded,
                    ["sawCompile"] = record.SawCompile,
                    ["expectsCompile"] = record.ExpectsCompile,
                    ["paths"] = new JArray(record.CoveredPaths),
                };
                if (record.OperationId is { } operationId)
                {
                    entry["operationId"] = operationId;
                }
                if (record.RequestSlot is { } slot)
                {
                    entry["requestSlot"] = slot;
                }
                if (record.RequestDomain is { } domain)
                {
                    entry["requestDomain"] = domain;
                }
                if (record.PackageFolder is { } folder)
                {
                    entry["packageFolder"] = folder;
                }
                entry["sawOwnImport"] = record.SawOwnImport;
                entry["requestSucceeded"] = record.RequestSucceeded;
                entry["expired"] = record.Expired;
                stored.Add(entry);
            }
            SessionState.SetString(SessionKey, stored.ToString(Formatting.None));
        }

        private static void ReadStored(List<Record> target)
        {
            var raw = SessionState.GetString(SessionKey, "");
            if (raw.Length == 0)
            {
                return;
            }
            try
            {
                if (JToken.Parse(raw) is not JArray entries)
                {
                    return;
                }
                for (var i = 0; i < entries.Count && target.Count < Capacity; i++)
                {
                    if (entries[i] is not JObject entry ||
                        entry["generation"] is not JValue { Type: JTokenType.Integer } generation ||
                        entry["runId"] is not JValue { Type: JTokenType.String } runId ||
                        entry["step"] is not JValue { Type: JTokenType.Integer } step ||
                        entry["kind"] is not JValue { Type: JTokenType.String } kind ||
                        !Enum.TryParse((string)kind.Value!, out Kind triggerKind))
                    {
                        continue;
                    }
                    var paths = new List<string>();
                    if (entry["paths"] is JArray storedPaths)
                    {
                        for (var j = 0; j < storedPaths.Count; j++)
                        {
                            if (storedPaths[j] is JValue { Type: JTokenType.String } path)
                            {
                                paths.Add((string)path.Value!);
                            }
                        }
                    }
                    var record = new Record(
                        (long)generation.Value!,
                        (string)runId.Value!,
                        (int)(long)step.Value!,
                        entry["attempt"] is JValue { Type: JTokenType.Integer } attempt
                            ? (int)(long)attempt.Value! : 0,
                        entry["operationId"] is JValue { Type: JTokenType.String } opId
                            ? (string)opId.Value! : null,
                        entry["operationVersion"] is JValue { Type: JTokenType.Integer } version
                            ? (int)(long)version.Value! : 0,
                        triggerKind,
                        entry["sessionId"] is JValue { Type: JTokenType.String } session
                            ? (string)session.Value! : string.Empty,
                        entry["domainGeneration"] is JValue { Type: JTokenType.Integer } domain
                            ? (int)(long)domain.Value! : 0,
                        paths,
                        entry["expectsCompile"] is JValue { Type: JTokenType.Boolean } expects
                            ? (bool)expects.Value!
                            : triggerKind != Kind.AssetImport || AnyCodePath(paths))
                    {
                        SawCompile = entry["sawCompile"] is JValue
                            { Type: JTokenType.Boolean } saw && (bool)saw.Value!,
                        Degraded = entry["degraded"] is JValue
                            { Type: JTokenType.Boolean } degraded && (bool)degraded.Value!,
                        RequestSlot = entry["requestSlot"] is JValue
                            { Type: JTokenType.Integer } slot
                                ? (int)(long)slot.Value! : (int?)null,
                        RequestDomain = entry["requestDomain"] is JValue
                            { Type: JTokenType.String } requestDomain
                                ? (string)requestDomain.Value! : null,
                        PackageFolder = entry["packageFolder"] is JValue
                            { Type: JTokenType.String } packageFolder
                                ? (string)packageFolder.Value! : null,
                        SawOwnImport = entry["sawOwnImport"] is JValue
                            { Type: JTokenType.Boolean } sawOwnImport &&
                                (bool)sawOwnImport.Value!,
                        RequestSucceeded = entry["requestSucceeded"] is JValue
                            { Type: JTokenType.Boolean } requestSucceeded &&
                                (bool)requestSucceeded.Value!,
                        Expired = entry["expired"] is JValue
                            { Type: JTokenType.Boolean } expired &&
                                (bool)expired.Value!,
                    };
                    target.Add(record);
                }
            }
            catch (Exception)
            {
                // A corrupted slot is dead evidence, not a failure — the
                // tracker starts from what could be read. Total on
                // purpose: ReadStored runs inside the install hook, and
                // a throwing restore would leave the compile/package
                // event hooks unattached.
            }
        }

        private static void OnCompilationStarted(object context) => OnCompileStarted();

        private static void OnCompilationFinished(object context) => OnCompileFinished();

        private static void OnRegisteredPackages(PackageRegistrationEventArgs _) =>
            OnPackageRegistrationSettled();
    }
}
