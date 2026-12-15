#nullable enable
// T-W3.8-04 [Edit] tests — local:T-W3.8-04:mcp-teardown-contract —
// fixture-signature guard for the Unity Test Framework lifecycle
// methods (Issue #769). UTF's EnumerableSetUpTearDownCommand keeps
// only [UnitySetUp]/[UnityTearDown] methods whose return type is
// IEnumerator and drops a void method with no warning — the
// McpStdioTransportTests teardown sat silently unrun for its whole
// life under a void signature. One reflection pass over every loaded
// OpWeave.*.Tests assembly fails on any lifecycle method UTF would
// skip, naming Type.Method and its return type. The scan-anchored
// assertions keep the guard honest: an empty scan can never pass.
// NUnit's [SetUp]/[TearDown]/[OneTimeSetUp]/[OneTimeTearDown] run
// synchronously and are not checked.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// <c>local:T-W3.8-04:mcp-teardown-contract</c> — every method
    /// carrying <c>[UnitySetUp]</c> or <c>[UnityTearDown]</c> in a
    /// loaded <c>OpWeave.*.Tests</c> assembly must return
    /// <see cref="IEnumerator"/>, the only signature UTF runs.
    /// </summary>
    internal sealed class UnityFixtureSignatureTests
    {
        private const BindingFlags LifecycleFlags =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.DeclaredOnly;

        // OpWeave.Pipeline.Tests compiles only where
        // com.unity.pipeline 0.9.1-exp.1 is installed (its asmdef's
        // OPWEAVE_PIPELINE_TESTS version define), so its fixture is
        // asserted only when the assembly is actually loaded.
        private const string PipelineTestsAssemblyName =
            "OpWeave.Pipeline.Tests";
        private const string McpTeardownEntry =
            "OpWeave.Pipeline.Tests.McpStdioTransportTests" +
            ".UnityTearDown";

        [Test]
        public void UnityLifecycleMethods_ReturnIEnumerator()
        {
            var inspected = new List<string>();
            var offenders = new List<string>();
            var pipelineTestsLoaded = false;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = assembly.GetName().Name;
                if (name is null ||
                    !name.StartsWith("OpWeave.", StringComparison.Ordinal) ||
                    !name.EndsWith(".Tests", StringComparison.Ordinal))
                {
                    continue;
                }
                if (name == PipelineTestsAssemblyName)
                {
                    pipelineTestsLoaded = true;
                }
                foreach (var type in LoadableTypes(assembly))
                {
                    foreach (var method in type.GetMethods(LifecycleFlags))
                    {
                        if (!method.IsDefined(
                                typeof(UnitySetUpAttribute), false) &&
                            !method.IsDefined(
                                typeof(UnityTearDownAttribute), false))
                        {
                            continue;
                        }
                        inspected.Add(type.FullName + "." + method.Name);
                        if (method.ReturnType != typeof(IEnumerator))
                        {
                            offenders.Add(
                                type.FullName + "." + method.Name +
                                " returns " + method.ReturnType.FullName);
                        }
                    }
                }
            }

            // A scan that found no fixture proves nothing — assert the
            // known IEnumerator lifecycle methods were inspected.
            var gitResumeTeardown =
                typeof(GitPackageResumeReloadTests).FullName +
                ".UnityTearDown";
            Assert.That(inspected, Does.Contain(gitResumeTeardown),
                "the guard never inspected " + gitResumeTeardown +
                " — the OpWeave.*.Tests scan is empty or broken");
            if (pipelineTestsLoaded)
            {
                Assert.That(inspected, Does.Contain(McpTeardownEntry),
                    "the guard never inspected " + McpTeardownEntry +
                    " though " + PipelineTestsAssemblyName +
                    " is loaded");
            }

            Assert.That(offenders, Is.Empty,
                "UTF runs only IEnumerator [UnitySetUp]/" +
                "[UnityTearDown] methods — a void one is skipped with " +
                "no warning:\n" + string.Join("\n", offenders));
        }

        // GetTypes throws ReflectionTypeLoadException when a single
        // type fails to load; the loadable remainder is still scanned.
        private static IEnumerable<Type> LoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                return e.Types.OfType<Type>();
            }
        }
    }
}
