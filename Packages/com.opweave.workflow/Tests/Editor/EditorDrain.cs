#nullable enable

using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// Settles the Editor between tests: crosses any pending compile or
    /// reload, then waits for a short quiet spell. The runner locks assembly
    /// reloads while a test runs, so a pending reload is crossed only through
    /// <see cref="DrainedScriptReload"/>, which unlocks it. Callers must relay
    /// <see cref="Run"/> with MoveNext from the test's own top-level
    /// enumerator, and rebuild it after a reload.
    /// </summary>
    internal static class EditorDrain
    {
        private const double TimeoutSec = 240.0;

        // Refresh is synchronous, and a compile it queues raises isCompiling
        // within a frame or two. The frame count keeps the proof on a slow
        // host, where half a second may hold very few frames.
        private const double QuietSec = 0.5;
        private const int QuietFrames = 10;

        // WaitForDomainReload.Perform polls the same flag. Unity exposes it
        // only to its own test framework.
        private static readonly MethodInfo? s_scriptReloadRequested =
            typeof(EditorApplication).Assembly
                .GetType("UnityEditorInternal.InternalEditorUtility")
                ?.GetMethod(
                    "IsScriptReloadRequested",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);

        /// <summary>Fails the fixture on a Unity version without the reload flag.</summary>
        internal static void RequireReloadProbe() =>
            Assert.That(
                s_scriptReloadRequested?.ReturnType, Is.EqualTo(typeof(bool)),
                "InternalEditorUtility.IsScriptReloadRequested() is unavailable on this " +
                "Unity version, so the drain cannot prove a deferred reload is crossed");

        internal static bool ScriptReloadRequested() =>
            (bool)s_scriptReloadRequested!.Invoke(null, null)!;

        internal static bool ReloadPending() =>
            ScriptReloadRequested() || EditorApplication.isCompiling;

        /// <param name="context">The test class and phase named in failures.</param>
        internal static IEnumerator Run(string context)
        {
            AssetDatabase.Refresh();
            var deadline = EditorApplication.timeSinceStartup + TimeoutSec;
            var nextRefreshAt = double.NegativeInfinity;
            var quietAt = -1.0;
            var quietFrames = 0;
            var confirming = false;
            for (;;)
            {
                if (EditorApplication.timeSinceStartup >= deadline)
                {
                    Assert.Fail(
                        context + " timed out after " + TimeoutSec +
                        " s draining the armed editor state " +
                        "(scriptReloadRequested: " + ScriptReloadRequested() +
                        ", isCompiling: " + EditorApplication.isCompiling +
                        ", isUpdating: " + EditorApplication.isUpdating + ")");
                }
                if (ReloadPending())
                {
                    quietAt = -1.0;
                    confirming = false;
                    yield return new DrainedScriptReload(context);
                    continue;
                }
                // The assembly query refuses for a moment before a queued compile
                // raises isCompiling. Wait it out on plain frames: with no reload
                // to follow, DrainedScriptReload would leave the lock released.
                if (EditorApplication.isUpdating || AssemblyQueryFails())
                {
                    quietAt = -1.0;
                    confirming = false;
                }
                else if (quietAt < 0.0)
                {
                    quietAt = EditorApplication.timeSinceStartup;
                    quietFrames = 0;
                }
                else if (++quietFrames >= QuietFrames &&
                         (confirming ||
                          EditorApplication.timeSinceStartup - quietAt >= QuietSec))
                {
                    if (confirming)
                    {
                        break;
                    }
                    // A change that landed during the window is still unimported.
                    // Import it, then require a second run of quiet frames.
                    AssetDatabase.Refresh();
                    confirming = true;
                    quietAt = -1.0;
                }
                if (EditorApplication.timeSinceStartup >= nextRefreshAt)
                {
                    AssetDatabase.Refresh();
                    nextRefreshAt = EditorApplication.timeSinceStartup + 1.0;
                }
                yield return null;
            }
            Assert.IsFalse(EditorUtility.scriptCompilationFailed,
                context + ": the project did not compile clean");
            Assert.IsFalse(EditorApplication.isCompiling,
                context + ": a script compile is still running");
            Assert.IsFalse(ScriptReloadRequested(),
                context + ": a script reload is still pending");
            Assert.IsFalse(AssemblyQueryFails(),
                context + ": the compilation pipeline cannot answer its assembly query");
        }

        internal static bool AssemblyQueryFails()
        {
            try
            {
                return CompilationPipeline.GetAssemblies(AssembliesType.Editor) is null ||
                    CompilationPipeline.GetAssemblies(AssembliesType.Player) is null;
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>
        /// WaitForDomainReload with a deadline. Yield it only while a reload is
        /// pending: unlocking an idle Editor would leave the lock released for
        /// the next test.
        /// </summary>
        internal sealed class DrainedScriptReload : IEditModeTestYieldInstruction
        {
            private readonly string m_context;

            internal DrainedScriptReload(string context)
            {
                m_context = context;
            }

            public bool ExpectDomainReload => true;
            public bool ExpectedPlaymodeState => false;

            public IEnumerator Perform()
            {
                // The runner must see the instruction before the reload starts.
                yield return null;

                var deadline = EditorApplication.timeSinceStartup + TimeoutSec;
                AssetDatabase.Refresh();
                EditorApplication.UnlockReloadAssemblies();
                while (ReloadPending())
                {
                    if (EditorApplication.timeSinceStartup >= deadline)
                    {
                        EditorApplication.LockReloadAssemblies();
                        Assert.Fail(
                            m_context + " timed out after " + TimeoutSec +
                            " s: the proven pending reload never crossed");
                    }
                    yield return null;
                }

                // Only a failed compile gets here without a reload.
                if (EditorUtility.scriptCompilationFailed)
                {
                    EditorApplication.LockReloadAssemblies();
                    Assert.Fail(m_context + ": script compilation failed");
                }
            }
        }
    }
}
