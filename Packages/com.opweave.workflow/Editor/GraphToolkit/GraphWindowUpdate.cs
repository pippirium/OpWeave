#nullable enable

using System;
using System.Reflection;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// Lets an open graph window show what OpWeave derives by itself (ports and
    /// diagnostics), without an undo step.
    /// </summary>
    /// <remarks>
    /// The only public way to update a window is an undo record. A record ends the
    /// redo history. It is also what the next undo takes back, and the pass after
    /// that undo makes a new one: whoever waits for a pass between two undos never
    /// gets back to the edit. So this does what <c>UndoBeginRecordGraph</c> and
    /// <c>UndoEndRecordGraph</c> do in a window, without their undo half. The
    /// members are internal to the toolkit. Where they are missing, the update is
    /// an undo record.
    /// </remarks>
    internal static class GraphWindowUpdate
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly MethodInfo? s_openedWindow = typeof(Graph).Assembly
            .GetType("Unity.GraphToolkit.Editor.Implementation.GraphViewEditorWindowImp")
            ?.GetMethod("GetOpenedWindow", Any);

        private static bool s_redrawAfterUndo;

        /// <summary>
        /// Runs <paramref name="change"/>, which says whether it changed anything.
        /// It is no edit, so a saved graph has nothing to save afterwards.
        /// </summary>
        internal static void Run(OpWeaveGraph graph, Func<bool> change)
        {
            try
            {
                var model = Member(graph, "m_Implementation")!;
                // A new wire or value marks the graph as changed, and closing its
                // window would ask to save what nobody edited.
                using var unmarked = (IDisposable)Call(model, "BlockAssetDirtyScope")!;
                if (StateOf(model) is not { } state)
                {
                    change();
                    return;
                }
                var changes = Call(model, "PushNewGraphChangeDescription");
                try
                {
                    if (change())
                    {
                        Update(state, "MarkUpdated", changes);
                        RedrawAfterUndo();
                    }
                }
                finally
                {
                    Call(model, "PopGraphChangeDescription");
                }
            }
            catch (MissingMemberException)
            {
                graph.UndoBeginRecordGraph("Refresh OpWeave ports");
                try
                {
                    change();
                }
                finally
                {
                    graph.UndoEndRecordGraph();
                }
            }
        }

        /// <summary>
        /// Lets the window that shows <paramref name="graph"/> process it again on
        /// its next update, or returns false when there is no such window.
        /// </summary>
        internal static bool Process(OpWeaveGraph graph)
        {
            try
            {
                if (StateOf(Member(graph, "m_Implementation")!) is not { } state)
                {
                    return false;
                }
                Update(state, "MarkGraphPropertiesChanged");
                return true;
            }
            catch (MissingMemberException)
            {
                return false;
            }
        }

        // An undo redraws only what its own record changed. What it takes back
        // besides, because an update without a record came later, is missing there.
        private static void RedrawAfterUndo()
        {
            if (s_redrawAfterUndo)
            {
                return;
            }
            s_redrawAfterUndo = true;
            Undo.undoRedoPerformed += () =>
            {
                foreach (var graph in OpWeaveGraphTracker.Live)
                {
                    try
                    {
                        if (StateOf(Member(graph, "m_Implementation")!) is { } state)
                        {
                            Update(state, "ForceCompleteUpdate");
                        }
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                    }
                }
            };
        }

        // The state a window observes, or null when no window shows the graph.
        private static object? StateOf(object model)
        {
            if (s_openedWindow is null)
            {
                throw new MissingMemberException("GraphViewEditorWindowImp", "GetOpenedWindow");
            }
            var window = s_openedWindow.Invoke(null, new[] { Member(model, "GraphObject") });
            var view = window is null ? null : Member(window, "GraphView");
            return view is null || !ReferenceEquals(Member(view, "GraphModel"), model)
                ? null
                : Member(Member(view, "GraphViewModel")!, "GraphModelState");
        }

        private static void Update(object state, string method, params object?[] arguments)
        {
            using var updater = (IDisposable)Member(state, "UpdateScope")!;
            Call(updater, method, arguments);
        }

        private static object? Member(object target, string name)
        {
            for (var type = target.GetType(); type is not null; type = type.BaseType)
            {
                if (type.GetProperty(name, Any) is { } property)
                {
                    return property.GetValue(target);
                }
                if (type.GetField(name, Any) is { } field)
                {
                    return field.GetValue(target);
                }
            }
            throw new MissingMemberException(target.GetType().FullName, name);
        }

        private static object? Call(object target, string name, params object?[] arguments)
        {
            for (var type = target.GetType(); type is not null; type = type.BaseType)
            {
                if (type.GetMethod(name, Any) is { } method)
                {
                    return method.Invoke(target, arguments);
                }
            }
            throw new MissingMemberException(target.GetType().FullName, name);
        }
    }
}
