#nullable enable

// T-W5.1-06 [Edit] production: the lane-local SPEC §H4 item 4 pre-start
// confirmation panel. GraphRunConfirmWindow cannot be reused because the
// Graph Toolkit assembly does not exist on Unity 6000.0; this panel mirrors
// its information content while the acceptance and approval engine remain
// the shared DocumentRunAcceptance path.

using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The SPEC §H4 item 4 pre-start confirmation panel of a human legacy
    /// GUI Run: one modal window listing EVERY ask effect the compiled Plan
    /// carries — each node's asked effects alongside its broader declared
    /// effects, the literal and bound inputs the approval covers and the
    /// custom/external Operations the Run would use — and approves them
    /// together. Choosing "Run" approves; "Decline" — or closing the window
    /// without choosing — declines, which the action reports as OW-PERM-003
    /// with no Run started.
    /// </summary>
    internal sealed class LegacyRunConfirmWindow : EditorWindow
    {
        /// <summary>The answer the modal leaves.</summary>
        internal enum Choice
        {
            /// <summary>The window closed before a choice — treated as declined.</summary>
            Pending = 0,

            /// <summary>The human approved every ask effect together — the Run starts.</summary>
            Run = 1,

            /// <summary>The human declined — no Run starts; the action surfaces OW-PERM-003.</summary>
            Decline = 2,
        }

        private RunApprovalDetail _detail = null!;
        private Vector2 _scroll;

        /// <summary>The answer the panel left — Decline when the window closed unanswered.</summary>
        internal Choice Decision { get; private set; } = Choice.Pending;

        /// <summary>
        /// Shows the confirmation panel modally and returns the human's
        /// answer; EditorWindow.ShowModal blocks until the window closes.
        /// </summary>
        /// <exception cref="System.ArgumentNullException"><paramref name="detail"/> is null.</exception>
        internal static Choice ShowModal(RunApprovalDetail detail)
        {
            if (detail is null)
            {
                throw new System.ArgumentNullException(nameof(detail));
            }
            var window = CreateInstance<LegacyRunConfirmWindow>();
            window._detail = detail;
            window.titleContent = new GUIContent("OpWeave: Confirm Run");
            window.minSize = new Vector2(480f, 360f);
            window.ShowModal();
            return window.Decision;
        }

        private void OnGUI()
        {
            var nodes = _detail.Nodes;
            EditorGUILayout.LabelField(
                "This workflow asks approval for the side effects below.",
                EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Plan", _detail.PlanHash);
            EditorGUILayout.Space();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                EditorGUILayout.LabelField(
                    node.NodeId + " — " + node.OperationId + " v" + node.Version,
                    EditorStyles.boldLabel);
                EditorGUILayout.LabelField(
                    "  asks: " + string.Join(", ", node.ApprovalEffects));
                if (node.ApprovalEffects.Count != node.Effects.Count)
                {
                    EditorGUILayout.LabelField(
                        "  all effects: " + string.Join(", ", node.Effects));
                }
                foreach (var input in node.ConstantInputs)
                {
                    EditorGUILayout.LabelField(
                        "  " + input.Key + " = " +
                        input.Value.ToToken().ToString());
                }
                foreach (var input in node.BoundInputs)
                {
                    EditorGUILayout.LabelField(
                        "  " + input.Key + " = " + input.Value);
                }
                var source = node.SourceFile ?? node.PackageId ?? node.AssemblyName;
                if (source is not null)
                {
                    EditorGUILayout.LabelField("  source: " + source);
                }
            }
            var used = _detail.UsedOperations;
            if (used.Count > 0)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField(
                    "Custom/external operations this Run uses:",
                    EditorStyles.boldLabel);
                for (var i = 0; i < used.Count; i++)
                {
                    var operation = used[i];
                    var source = operation.SourceFile ??
                        operation.PackageId ?? operation.AssemblyName ?? "unresolved";
                    EditorGUILayout.LabelField(
                        "  " + operation.NodeId + " — " + operation.OperationId +
                        " v" + operation.Version + " (" + source + ")");
                }
            }
            EditorGUILayout.EndScrollView();
            GUILayout.FlexibleSpace();
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Run"))
            {
                Decision = Choice.Run;
                Close();
            }
            if (GUILayout.Button("Decline"))
            {
                Decision = Choice.Decline;
                Close();
            }
            EditorGUILayout.EndHorizontal();
        }

        private void OnDestroy()
        {
            // A window closed unanswered declines: a Run must never start on
            // a panel the human did not approve (SPEC §H4 item 4).
            if (Decision == Choice.Pending)
            {
                Decision = Choice.Decline;
            }
        }
    }
}
