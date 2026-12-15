#nullable enable

// T-W5.1-05 [Edit] production: the "add an Operation" picker of SPEC §H9
// 仕様 3 — a small IMGUI window over the §C6 search (Japanese and
// English, origin shown) whose "Add" writes the node into the document
// through the window's funnel; core.start stays out of the candidates
// while the document has one (§H9 仕様 2).

using System;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.Core.Search;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The modal "Add Operation" picker. Opened by
    /// <see cref="LegacyWorkflowWindow"/> at a document position (canvas
    /// context menu, drag-drop on empty canvas); searching runs the §C6
    /// query live through <see cref="LegacyOperationSearch"/> and
    /// choosing an item funnels an add-node edit back to the owner
    /// window — the picker itself never touches the document.
    /// </summary>
    internal sealed class LegacyAddOperationWindow : EditorWindow
    {
        private string _query = "";
        private Vector2 _scroll;
        private Vector2 _position;

        // The owner's funnels — set by Open: the current document (the
        // candidate filter re-reads it so a start node added meanwhile
        // closes the set) and the add-node command.
        private Func<WorkflowDocument>? _document;
        private Func<RegisteredOperation, Vector2, LegacyEditResult>? _add;

        private string? _searchedQuery;
        private WorkflowDocument? _searchedDocument;
        private Result<OperationSearchPage>? _page;

        /// <summary>
        /// Opens the picker over <paramref name="position"/> (document
        /// coordinates), funneling the chosen
        /// <see cref="RegisteredOperation"/> to
        /// <paramref name="add"/> — the owner window's add-node edit.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyAddOperationWindow Open(
            Vector2 position,
            Func<WorkflowDocument> document,
            Func<RegisteredOperation, Vector2, LegacyEditResult> add)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (add is null)
            {
                throw new ArgumentNullException(nameof(add));
            }
            var window = GetWindow<LegacyAddOperationWindow>(
                utility: true, title: "Add Operation");
            window.minSize = new Vector2(320f, 300f);
            window._position = position;
            window._document = document;
            window._add = add;
            window._searchedQuery = null;
            window.Show();
            return window;
        }

        // The current candidate page — recomputed only when the query or
        // the underlying document moves (IMGUI runs OnGUI per event; the
        // search itself is an in-memory index scan).
        private Result<OperationSearchPage>? Candidates()
        {
            var document = _document?.Invoke();
            if (document is null)
            {
                return null;
            }
            if (_page is not null &&
                string.Equals(_searchedQuery, _query, StringComparison.Ordinal) &&
                ReferenceEquals(_searchedDocument, document))
            {
                return _page;
            }
            _searchedQuery = _query;
            _searchedDocument = document;
            _page = LegacyOperationSearch.AddCandidates(
                new OperationSearchRequest { Query = _query },
                document);
            return _page;
        }

        private void OnGUI()
        {
            var document = _document?.Invoke();
            if (document is null || _add is null)
            {
                EditorGUILayout.HelpBox(
                    "No document is attached.", MessageType.Info);
                return;
            }
            var next = EditorGUILayout.TextField("Search", _query);
            if (!string.Equals(next, _query, StringComparison.Ordinal))
            {
                _query = next;
            }
            var page = Candidates();
            if (page is null)
            {
                return;
            }
            var result = page.Value;
            if (!result.Ok || result.Value is not { } searchPage)
            {
                foreach (var diagnostic in result.Diagnostics)
                {
                    EditorGUILayout.HelpBox(
                        diagnostic.Code + ": " + diagnostic.Message,
                        MessageType.Error);
                }
                return;
            }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            foreach (var item in searchPage.Items)
            {
                var operation = item.Operation;
                using (new EditorGUILayout.VerticalScope("box"))
                {
                    EditorGUILayout.LabelField(
                        item.DisplayName + "  —  " +
                        operation.Descriptor.Id + " v" +
                        operation.Descriptor.Version,
                        EditorStyles.boldLabel);
                    EditorGUILayout.LabelField(
                        operation.Origin.ToString() +
                        (item.Summary is { Length: > 0 } summary
                            ? "  ·  " + summary
                            : ""),
                        EditorStyles.miniLabel);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("Add", GUILayout.Width(56f)))
                        {
                            _add(operation, _position);
                            Close();
                        }
                    }
                }
            }
            if (searchPage.Items.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "No Operations match.", MessageType.Info);
            }
            // The picker shows the §C6 default page (10 items); a further
            // page exists when the search returned a continuation.
            if (searchPage.NextOffset is not null)
            {
                EditorGUILayout.HelpBox(
                    "More Operations match. Refine the search to narrow the list.",
                    MessageType.Info);
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
