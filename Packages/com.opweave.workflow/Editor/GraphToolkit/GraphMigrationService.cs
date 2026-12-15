#nullable enable

// T-W5.3-25 — explicit graph-buffer migration lane. Preview reads the graph's
// linked .opweave.json revision under the per-path coordinator lock and
// performs no mutation. Apply re-reads and re-checks exactly that revision,
// then imports the already-previewed migrated document in GraphJsonConverter's
// single Undo scope. It never writes JSON, moves sync baselines or marks sync.

using System;
using System.IO;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Migration;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;

namespace OpWeave.GraphToolkit
{
    internal enum GraphMigrationApplyStatus
    {
        Applied = 0,
        StaleSource = 1,
        Refused = 2,
    }

    internal sealed class GraphMigrationPreviewSession
    {
        internal GraphMigrationPreviewSession(
            OpWeaveGraph graph, string displayPath, string resolvedPath,
            string sourceText, WorkflowMigrationPreview preview,
            bool bufferMatchesSource, string bufferFingerprint,
            string bufferUnavailableReason)
        {
            Graph = graph;
            DisplayPath = displayPath;
            ResolvedPath = resolvedPath;
            SourceText = sourceText;
            Preview = preview;
            BufferMatchesSource = bufferMatchesSource;
            BufferFingerprint = bufferFingerprint;
            BufferUnavailableReason = bufferUnavailableReason;
        }

        internal OpWeaveGraph Graph { get; }
        internal string DisplayPath { get; }
        internal string ResolvedPath { get; }
        internal string SourceText { get; }
        internal WorkflowMigrationPreview Preview { get; }

        // The facts that make Apply an explicit buffer mutation rather than a
        // blind overwrite: at consent time the buffer was still the canonical
        // post-import representation, exported exactly the previewed source,
        // had its inspectable destructible editor state fingerprinted, and had
        // no destructible state the guard failed to account for.
        internal bool BufferMatchesSource { get; }
        internal string BufferFingerprint { get; }
        internal string BufferUnavailableReason { get; }

        internal bool BufferCanApply =>
            BufferMatchesSource && BufferUnavailableReason.Length == 0;

        internal string? BufferBlockedReason()
        {
            if (BufferUnavailableReason.Length != 0) return BufferUnavailableReason;
            return BufferMatchesSource
                ? null
                : "The graph buffer does not contain exactly the previewed workflow source; no migration was applied.";
        }
    }

    internal sealed class GraphMigrationPreviewResult
    {
        internal GraphMigrationPreviewResult(GraphMigrationPreviewSession? session, string message)
        {
            Session = session;
            Message = message;
        }
        internal GraphMigrationPreviewSession? Session { get; }
        internal string Message { get; }
    }

    internal sealed class GraphMigrationApplyResult
    {
        internal GraphMigrationApplyResult(GraphMigrationApplyStatus status, string message)
        {
            Status = status;
            Message = message;
        }
        internal GraphMigrationApplyStatus Status { get; }
        internal string Message { get; }
    }

    internal static class GraphMigrationService
    {
        private static readonly Encoding s_utf8 = new UTF8Encoding(false, true);

        // Tests may install schema migrations; production has no v1 schema
        // migrations. Operation migrations always come from the live snapshot.
        internal static Func<System.Collections.Generic.IReadOnlyList<IWorkflowMigration>>
            WorkflowMigrations = static () => Array.Empty<IWorkflowMigration>();

        internal static GraphMigrationPreviewResult CreatePreview(OpWeaveGraph graph)
        {
            if (graph is null) throw new ArgumentNullException(nameof(graph));
            if (string.IsNullOrEmpty(graph.jsonPath))
            {
                return new GraphMigrationPreviewResult(null,
                    "The graph is not linked to a workflow JSON file.");
            }
            var coordinator = GraphJsonSync.Coordinator();
            var resolved = coordinator.ResolveOwnedPath(graph.jsonPath);
            if (resolved.Status != PathResolveStatus.Resolved || resolved.ResolvedPath is null)
            {
                return new GraphMigrationPreviewResult(null,
                    "The linked workflow JSON path cannot be used.");
            }
            var acquired = coordinator.TryAcquire(resolved.ResolvedPath);
            if (acquired.Status != AcquireStatus.Acquired || acquired.Lock is null)
            {
                return new GraphMigrationPreviewResult(null,
                    acquired.Status == AcquireStatus.Busy
                        ? "The linked workflow JSON is busy in another editor or process."
                        : "The linked workflow JSON lock could not be acquired.");
            }
            using (acquired.Lock)
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(resolved.ResolvedPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                    e is System.Security.SecurityException || e is NotSupportedException)
                {
                    return new GraphMigrationPreviewResult(null,
                        "The linked workflow JSON could not be read.");
                }
                string text;
                try
                {
                    text = s_utf8.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return new GraphMigrationPreviewResult(null,
                        "The linked workflow JSON is not valid UTF-8.");
                }
                var snapshotSource = GraphToolkitRegistry.SnapshotSource;
                var snapshot = snapshotSource?.Invoke();
                if (snapshotSource is null || snapshot is null)
                {
                    return new GraphMigrationPreviewResult(null,
                        "The operation registry is unavailable.");
                }
                var revision = JsonSaveCoordinator.Sha256Hex(bytes);
                var preview = WorkflowMigrationPreviewBuilder.Build(
                    text,
                    revision,
                    WorkflowMigrations(),
                    new OperationMigrationCatalog(snapshot),
                    GraphLiveValidation.PolicyEnvironment,
                    snapshotSource);
                var buffer = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, text, preview.SourceDocument);
                return new GraphMigrationPreviewResult(
                    new GraphMigrationPreviewSession(
                        graph, graph.jsonPath, resolved.ResolvedPath, text, preview,
                        buffer.MatchesSource, buffer.StructuralFingerprint,
                        buffer.Available ? "" : buffer.UnavailableReason),
                    "Migration preview is ready.");
            }
        }

        internal static GraphMigrationApplyResult Apply(GraphMigrationPreviewSession session)
        {
            if (session is null) throw new ArgumentNullException(nameof(session));
            var preview = session.Preview;
            var blocked = preview.ApplyBlockedReason() ?? session.BufferBlockedReason();
            if (blocked is not null)
            {
                return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused, blocked);
            }
            var coordinator = GraphJsonSync.Coordinator();
            var resolved = coordinator.ResolveOwnedPath(session.Graph.jsonPath);
            if (resolved.Status != PathResolveStatus.Resolved || resolved.ResolvedPath is null ||
                !string.Equals(resolved.ResolvedPath, session.ResolvedPath, StringComparison.Ordinal))
            {
                return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                    "The linked workflow JSON path no longer resolves to the previewed file.");
            }
            var acquired = coordinator.TryAcquire(resolved.ResolvedPath);
            if (acquired.Status != AcquireStatus.Acquired || acquired.Lock is null)
            {
                return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                    acquired.Status == AcquireStatus.Busy
                        ? "The linked workflow JSON is busy in another editor or process."
                        : "The linked workflow JSON lock could not be acquired.");
            }
            using (acquired.Lock)
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(resolved.ResolvedPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                    e is System.Security.SecurityException || e is NotSupportedException)
                {
                    return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                        "The linked workflow JSON could not be re-read.");
                }
                if (!string.Equals(JsonSaveCoordinator.Sha256Hex(bytes), preview.SourceRevision,
                        StringComparison.Ordinal))
                {
                    return new GraphMigrationApplyResult(GraphMigrationApplyStatus.StaleSource,
                        "The workflow JSON changed after the preview; no migration was applied.");
                }

                // Re-prove the exact editor buffer under the same lock before
                // Import replaces it. The canonical post-import zero point
                // rejects GUI-only/noncanonical state semantic export cannot
                // see; semantic equality ties that canonical buffer to the
                // previewed source; the session fingerprint catches any
                // accounted edit made after consent. Every check fails closed
                // and none weakens the source-file revision check above.
                var buffer = GraphMigrationBufferGuard.CaptureBuffer(
                    session.Graph, session.SourceText, preview.SourceDocument);
                if (!string.Equals(buffer.StructuralFingerprint, session.BufferFingerprint,
                        StringComparison.Ordinal))
                {
                    return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                        "The graph buffer changed after the preview; no migration was applied.");
                }
                if (!buffer.Available)
                {
                    return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                        buffer.UnavailableReason);
                }
                if (!buffer.MatchesSource)
                {
                    return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Refused,
                        "The graph buffer does not contain exactly the previewed workflow source; no migration was applied.");
                }

                var carrier = GraphMigrationOverlay.CreateCarrier(
                    preview.SourceDocument!, preview.MigratedToken!, preview.SourceRevision);
                GraphJsonConverter.Import(session.Graph, preview.MigratedDocument!, carrier);
                return new GraphMigrationApplyResult(GraphMigrationApplyStatus.Applied,
                    "The migration was applied to the graph buffer; save the JSON explicitly to publish it.");
            }
        }
    }
}
