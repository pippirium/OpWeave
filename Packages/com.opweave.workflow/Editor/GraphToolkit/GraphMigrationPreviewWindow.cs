#nullable enable

// T-W5.3-25 — explicit human consent surface for a linked workflow migration.
// The window renders the path, byte revision, ordered migration steps, the
// complete semantic diff and validation diagnostics before any mutation. Its
// close button and Cancel button are both pure cancellation; only Apply calls
// the revision-checked graph-buffer import.

using OpWeave.DocumentServices;
using UnityEditor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    internal sealed class GraphMigrationPreviewWindow : EditorWindow
    {
        private GraphMigrationPreviewSession? _session;
        private Vector2 _scroll;
        private string? _result;

        internal static void Open(GraphMigrationPreviewSession session)
        {
            var window = GetWindow<GraphMigrationPreviewWindow>();
            window.titleContent = new GUIContent("Workflow Migration Preview");
            window.minSize = new Vector2(520f, 420f);
            window._session = session;
            window._result = null;
            window.Show();
            window.Focus();
        }

        private static void ReadonlyBlock(string text)
        {
            var lines = text.Split('\n').Length + 1;
            EditorGUILayout.TextArea(
                text,
                EditorStyles.textArea,
                GUILayout.Height(Mathf.Max(54f, 18f * lines)));
        }

        private void OnGUI()
        {
            if (_session is null)
            {
                EditorGUILayout.HelpBox("No migration preview is open.", MessageType.Info);
                return;
            }
            var preview = _session.Preview;
            EditorGUILayout.LabelField("Workflow", _session.DisplayPath);
            EditorGUILayout.LabelField("Source revision", preview.SourceRevision);
            EditorGUILayout.LabelField("Status", preview.Status.ToString());
            EditorGUILayout.Space();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("Ordered migration steps", EditorStyles.boldLabel);
            ReadonlyBlock(WorkflowMigrationPreviewText.RenderOrderedChanges(preview.OrderedChanges));
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Semantic diff", EditorStyles.boldLabel);
            ReadonlyBlock(WorkflowMigrationPreviewText.RenderDiff(preview.Diff));
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Migration diagnostics", EditorStyles.boldLabel);
            ReadonlyBlock(WorkflowMigrationPreviewText.RenderDiagnostics(preview.MigrationDiagnostics));
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Validation diagnostics before apply", EditorStyles.boldLabel);
            ReadonlyBlock(WorkflowMigrationPreviewText.RenderDiagnostics(preview.ValidationDiagnostics));
            EditorGUILayout.EndScrollView();

            if (!preview.CanApply)
            {
                EditorGUILayout.HelpBox(
                    preview.ApplyBlockedReason() ?? "The migration preview is not applicable.",
                    MessageType.Warning);
            }
            else if (!_session.BufferCanApply)
            {
                EditorGUILayout.HelpBox(
                    _session.BufferBlockedReason() ?? "The graph buffer is not the previewed workflow source.",
                    MessageType.Warning);
            }
            if (!string.IsNullOrEmpty(_result))
            {
                EditorGUILayout.HelpBox(_result!, MessageType.Info);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!preview.CanApply || !_session.BufferCanApply))
                {
                    if (GUILayout.Button("Apply to Graph Buffer"))
                    {
                        ApplyFromButton();
                    }
                }
                if (GUILayout.Button("Cancel"))
                {
                    CancelFromButton();
                }
            }
        }

        // The exact actions wired to the IMGUI buttons above. EditMode tests
        // cannot synthesize trustworthy OS-level hit tests under the
        // batchmode/-nographics acceptance host, but they can open the real
        // window and invoke these exact button handlers rather than bypassing
        // the window to call GraphMigrationService directly.
        internal void ApplyFromButton()
        {
            if (_session is null)
            {
                return;
            }
            var result = GraphMigrationService.Apply(_session);
            if (result.Status == GraphMigrationApplyStatus.Applied)
            {
                Close();
                return;
            }
            _result = result.Message;
        }

        internal void CancelFromButton() => Close();
    }
}
