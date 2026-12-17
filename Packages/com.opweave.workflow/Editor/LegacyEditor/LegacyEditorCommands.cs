#nullable enable

// T-W5.1-04 [Edit] production: the SPEC §H9 仕様 1 entry points —
// Window > OpWeave > Workflow Editor, opening a .opweave.json selected
// in the Project window, the New/Open/Import/Export pickers and the
// one-window-per-document-path registry.

using System;
using System.Collections.Generic;
using System.IO;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    internal static class LegacyEditorCommands
    {
        /// <summary>The main-menu path the spec names (SPEC §H9 仕様 1).</summary>
        internal const string WindowMenuPath = "Window/OpWeave/Workflow Editor";

        /// <summary>The workflow file form the lane owns.</summary>
        internal const string WorkflowExtension = ".opweave.json";

        /// <summary>
        /// The new-workflow picker's answer, or null for the production
        /// default — <see cref="EditorUtility.SaveFilePanel"/>. Tests
        /// install a path and restore null afterwards.
        /// </summary>
        internal static Func<string?>? NewPathProvider { get; set; }

        /// <summary>The open picker's answer, or null for the production default.</summary>
        internal static Func<string?>? OpenPathProvider { get; set; }

        /// <summary>The import picker's answer, or null for the production default.</summary>
        internal static Func<string?>? ImportPathProvider { get; set; }

        /// <summary>The export picker's answer, or null for the production default.</summary>
        internal static Func<string?>? ExportPathProvider { get; set; }

        /// <summary>
        /// The window-presentation seam: production shows and focuses
        /// the window; an EditMode fixture installs a no-op so the
        /// document lifecycle runs on a detached ScriptableObject window
        /// — on a headless lane (-batchmode -nographics) a real Show
        /// only logs the graphics-device error and adds no behaviour the
        /// lifecycle needs (SPEC §H9 テスト: an Ignored result is not
        /// evidence, so the lifecycle tests run this way rather than
        /// skipping).
        /// </summary>
        internal static Action<LegacyWorkflowWindow>? WindowPresenter { get; set; }

        // Shows and focuses a bound window through the presentation
        // seam — the deferred open check is already scheduled by the
        // caller, so the Focus a real Show raises never runs the check
        // a second time.
        private static void Present(LegacyWorkflowWindow window)
        {
            if (WindowPresenter is { } presenter)
            {
                presenter(window);
                return;
            }
            window.Show();
            window.Focus();
        }

        // ── Menu and asset-open entry points ─────────────────────────

        [MenuItem(WindowMenuPath)]
        private static void OpenShellMenu()
        {
            var window = EditorWindow.GetWindow<LegacyWorkflowWindow>();
            // A window already bound to its document keeps the
            // document's title — only an unbound shell takes the bare
            // name.
            if (window.BoundPath.Length == 0)
            {
                window.titleContent = new GUIContent("Workflow Editor");
            }
            window.Show();
        }

        // The Project-window open of a selected .opweave.json (SPEC §H9
        // 仕様 1): the same path opens its single document window — a
        // second open focuses the existing one.
#if UNITY_6000_5_OR_NEWER
        [OnOpenAsset]
        private static bool OnOpenWorkflowJson(EntityId entityId, int line)
        {
            var path = AssetDatabase.GetAssetPath(entityId);
#else
        [OnOpenAsset]
        private static bool OnOpenWorkflowJson(int instanceID, int line)
        {
            var path = AssetDatabase.GetAssetPath(instanceID);
#endif
            if (path is null ||
                !path.EndsWith(WorkflowExtension, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            OpenForPath(path, null);
            return true;
        }

        // ── One window per document path ─────────────────────────────

        // The window bound to a path, wherever it lives — a live-instance
        // scan keyed by the normalized full path (reliable across a domain
        // reload, when no registry state survives anyway).
        internal static LegacyWorkflowWindow? FindWindowFor(string storedPath)
        {
            var key = PathKey(storedPath);
            foreach (var window in Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>())
            {
                if (window.BoundPath.Length != 0 &&
                    string.Equals(PathKey(window.BoundPath), key, StringComparison.Ordinal))
                {
                    return window;
                }
            }
            return null;
        }

        /// <summary>
        /// Opens <paramref name="path"/> in its document window (SPEC §H9
        /// 仕様 1): an existing window for the path is focused; an unbound
        /// shell window the command came from binds itself; otherwise a
        /// new window is created and shown. Returns null when the file
        /// cannot be opened (the window reports the refusal itself).
        /// </summary>
        internal static LegacyWorkflowWindow? OpenForPath(
            string path, LegacyWorkflowWindow? shell)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            var stored = ToStoredPath(path);
            if (FindWindowFor(stored) is { } existing)
            {
                Present(existing);
                return existing;
            }
            var window = shell is not null && shell.BoundPath.Length == 0 &&
                shell.Document is null
                    ? shell
                    : ScriptableObject.CreateInstance<LegacyWorkflowWindow>();
            if (!window.InitializeForOpen(stored))
            {
                if (!ReferenceEquals(window, shell))
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
                return null;
            }
            // The open check is deferred past the editor's settle point —
            // it reconciles any pending intent record for this path. It
            // is scheduled before the window is presented so the Focus a
            // real Show raises finds the scheduled state and the check
            // runs exactly once (OnFocus skips while a check is
            // scheduled).
            window.ScheduleOpenCheck();
            Present(window);
            return window;
        }

        /// <summary>The "Open..." command — a file picker, then <see cref="OpenForPath"/>.</summary>
        internal static LegacyWorkflowWindow? OpenWithPicker(
            LegacyWorkflowWindow? shell)
        {
            // A test provider's answer is final — its null is the
            // cancelled pick, never a fall-through to the real picker.
            var path = OpenPathProvider is { } provider
                ? provider()
                : SelectOpenPath();
            return path is null ? null : OpenForPath(path, shell);
        }

        /// <summary>
        /// The "New Workflow..." command (SPEC §H9 仕様 2): the user
        /// chooses a project-local path; the seeded document (exactly one
        /// current-version core.start; id/title from the file name per
        /// the shared seed rule) opens in a window whose first write is
        /// the §H7.3 create-only publish — an existing file is refused
        /// without exception.
        /// </summary>
        internal static LegacyWorkflowWindow? NewWorkflow()
        {
            // A test provider's answer is final — its null is the
            // cancelled pick, never a fall-through to the real picker.
            var chosen = NewPathProvider is { } provider
                ? provider()
                : SelectNewPath();
            if (string.IsNullOrEmpty(chosen))
            {
                return null;
            }
            var normalized = NormalizeWorkflowPath(chosen);
            if (normalized is null)
            {
                LegacySyncDialog.Report(
                    "New Workflow",
                    "the workflow file must live inside the project");
                return null;
            }
            var stored = ToStoredPath(normalized);
            if (FindWindowFor(stored) is { } existing)
            {
                Present(existing);
                LegacySyncDialog.Report(
                    "New Workflow",
                    "the document at " + stored + " is already open");
                return existing;
            }
            // The friendly refusal for the common case — the publish
            // itself still enforces create-only atomically if a file
            // appears between this check and the write.
            if (File.Exists(FullPathOf(stored)))
            {
                LegacySyncDialog.Report(
                    "New Workflow",
                    "a file already exists at " + stored +
                    " — creation is create-only and never overwrites");
                return null;
            }
            var window = ScriptableObject.CreateInstance<LegacyWorkflowWindow>();
            var seeded = window.InitializeForCreate(stored);
            if (!seeded.Ok || seeded.Value is null)
            {
                // The seed's own failure is reported and refused — it
                // must never reach the §H7 export as an unguarded
                // document (SPEC §0.6 SG-17).
                UnityEngine.Object.DestroyImmediate(window);
                LegacySyncDialog.Report(
                    "New Workflow",
                    "the workflow document could not be seeded: " +
                    Describe(seeded.Diagnostics));
                return null;
            }
            var result = LegacyJsonSync.Save(window, null);
            Present(window);
            if (result.Outcome == DocumentSyncOutcome.Refused)
            {
                // A raced file: the document stays unsaved in the window —
                // nothing is silently discarded.
                LegacySyncDialog.Report(
                    "New Workflow",
                    "creation refused: " +
                    (result.Check.ErrorMessage ?? result.Check.State.ToString()));
            }
            return window;
        }

        /// <summary>
        /// The creation seed document (SPEC §H9 仕様 2): the shared
        /// <see cref="WorkflowDocumentSeed"/> supplies schemaVersion, the
        /// file-name-derived id and title exactly as the 6000.5 GUI's
        /// first creation, plus exactly one core.start node at the
        /// registry's current version (appendix I: 1 while the snapshot
        /// is unavailable).
        /// </summary>
        internal static Result<WorkflowDocument> BuildSeedDocument(string storedPath)
        {
            var seed = WorkflowDocumentSeed.Create(SeedStemPath(storedPath));
            if (!seed.Ok || seed.Value is null)
            {
                return seed;
            }
            var version = LegacyJsonSync.RegistrySnapshot
                ?.FindLatest("core.start")?.Descriptor?.Version ?? 1;
            var data = WorkflowDocumentSession.ToData(seed.Value);
            data.Nodes ??= new List<NodeData>();
            data.Nodes.Add(new NodeData
            {
                Id = "start",
                Operation = "core.start",
                Version = version,
            });
            return WorkflowDocument.Create(data);
        }

        // ── File pickers (production seams + test providers) ─────────

        internal static string? SelectImportPath()
        {
            if (ImportPathProvider is { } provider)
            {
                return provider();
            }
            if (Application.isBatchMode)
            {
                return null;
            }
            return EditorUtility.OpenFilePanelWithFilters(
                "Import Workflow JSON",
                "",
                new[] { "OpWeave workflow JSON", "opweave.json,json", "All files", "*" });
        }

        internal static string? SelectExportPath()
        {
            if (ExportPathProvider is { } provider)
            {
                return provider();
            }
            if (Application.isBatchMode)
            {
                return null;
            }
            return EditorUtility.SaveFilePanel(
                "Export Workflow JSON", "", "workflow.opweave.json", "json");
        }

        private static string? SelectNewPath()
        {
            if (Application.isBatchMode)
            {
                return null;
            }
            return EditorUtility.SaveFilePanel(
                "New Workflow", "",
                "NewWorkflow.opweave.json", "json");
        }

        private static string? SelectOpenPath()
        {
            if (Application.isBatchMode)
            {
                return null;
            }
            return EditorUtility.OpenFilePanelWithFilters(
                "Open Workflow",
                "",
                new[] { "OpWeave workflow JSON", "opweave.json", "All files", "*" });
        }

        // ── Path plumbing ────────────────────────────────────────────

        internal static string ProjectRootPath() =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        // The stored link form: project-relative ("Assets/...") when the
        // path lives under the project root, else the full path.
        internal static string ToStoredPath(string path)
        {
            var full = Path.GetFullPath(path);
            var root = ProjectRootPath();
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return full.Substring(root.Length)
                    .TrimStart('/', '\\').Replace('\\', '/');
            }
            return full;
        }

        internal static string FullPathOf(string storedPath) =>
            Path.IsPathRooted(storedPath)
                ? Path.GetFullPath(storedPath)
                : Path.GetFullPath(Path.Combine(ProjectRootPath(), storedPath));

        // The seed-identity stem of a workflow file path: the GTK lane
        // hands the seed its ".opweavegraph" backing asset so the file
        // name minus extension yields the workflow name; the document
        // file's extension is the whole ".opweave.json" suffix, so the
        // same rule strips exactly that — "Foo.opweave.json" seeds
        // "Foo", never "Foo.opweave" (SPEC §H9 仕様 2).
        internal static string SeedStemPath(string path) =>
            path.EndsWith(WorkflowExtension, StringComparison.OrdinalIgnoreCase)
                ? path.Substring(0, path.Length - WorkflowExtension.Length)
                : path;

        // The window-registry key: the normalized absolute path,
        // case-folded for the Windows filesystem.
        private static string PathKey(string storedPath) =>
            FullPathOf(storedPath).Replace('\\', '/').ToLowerInvariant();

        // A creation target must resolve to the .opweave.json form inside
        // the project; returns the normalized absolute path or null.
        private static string? NormalizeWorkflowPath(string chosen)
        {
            var path = chosen;
            if (!path.EndsWith(WorkflowExtension, StringComparison.OrdinalIgnoreCase))
            {
                path = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? path.Substring(0, path.Length - ".json".Length) + WorkflowExtension
                    : path + WorkflowExtension;
            }
            var full = Path.GetFullPath(path);
            return full.StartsWith(ProjectRootPath(), StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }

        // The one-line diagnostics form a refusal report shows.
        private static string Describe(IReadOnlyList<Diagnostic> diagnostics) =>
            diagnostics.Count == 0
                ? "the document is not valid"
                : diagnostics[0].Code + " " + diagnostics[0].Message;

        internal static void ClearCommandTestState()
        {
            NewPathProvider = null;
            OpenPathProvider = null;
            ImportPathProvider = null;
            ExportPathProvider = null;
            WindowPresenter = null;
        }
    }
}
