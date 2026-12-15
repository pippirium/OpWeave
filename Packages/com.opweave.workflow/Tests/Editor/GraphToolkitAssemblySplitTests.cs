#nullable enable
// T-W5.3-18 [Edit] structural guard for the Graph Toolkit test-assembly
// split (SPEC §H7, §0.6 SG-17). Every compile-time Graph Toolkit-dependent
// test source must live in the UNITY_6000_5_OR_NEWER-gated
// OpWeave.GraphToolkit.Tests assembly under Tests/Editor/GraphToolkit/;
// the shared OpWeave.UnityAdapter.Tests assembly must stay compilable on
// Unity 6000.0 with no OpWeave.GraphToolkit or Unity.GraphToolkit.*
// reference. This file is deliberately dependency-free — it uses only
// System.*, NUnit, UnityEditor.Compilation, UnityEngine.JsonUtility and
// reflection, so it collects and runs on both Editor lines.
//
// Inspection sources, in order of authority:
//   - the compiled reference table of OpWeave.UnityAdapter.Tests
//     (Assembly.GetReferencedAssemblies, the SPEC §H2 item 7 approach of
//     AssemblyReferenceInspector — immune to the testables injection that
//     makes compiler argument lists unreliable);
//   - Unity's actual compilation assembly assignments
//     (CompilationPipeline.GetAssemblies(AssembliesType.Editor)
//     .sourceFiles) for per-source compile-time dependency classification;
//   - the on-disk asmdef JSON and a disk scan of Tests/**, both readable
//     even where the gated assembly does not compile.
//
// Pure helpers (SourceHasGraphToolkitDependency, ForbiddenReferences,
// PresenceViolation) are exercised by positive and negative self-tests so
// the inspection cannot pass vacuously.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine;
using CompilationAssembly = UnityEditor.Compilation.Assembly;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class GraphToolkitAssemblySplitTests
    {
        private const string SharedTestAssemblyName = "OpWeave.UnityAdapter.Tests";
        private const string GatedTestAssemblyName = "OpWeave.GraphToolkit.Tests";
        private const string GatedProductionAssemblyName = "OpWeave.GraphToolkit";
        private const string GatedAsmdefFileName = "OpWeave.GraphToolkit.Tests.asmdef";
        private const string GatedDirectoryName = "GraphToolkit";
        private const string GateConstraint = "UNITY_6000_5_OR_NEWER";
        private const string TestConstraint = "UNITY_INCLUDE_TESTS";

        // ----- helpers kept pure so the self-tests can drive them -----

        /// <summary>
        /// Removes // and /* */ comments plus string and char literals so the
        /// classifier sees only compilable tokens. Interpolation holes are
        /// kept — their content is real code that can name a Graph Toolkit
        /// type.
        /// </summary>
        internal static string StripCommentsAndLiterals(string source)
        {
            var output = new StringBuilder(source.Length);
            var i = 0;
            while (i < source.Length)
            {
                var c = source[i];
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    var end = source.IndexOf('\n', i);
                    i = end < 0 ? source.Length : end;
                }
                else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var stop = end < 0 ? source.Length : end + 2;
                    for (var k = i; k < stop; k++)
                    {
                        if (source[k] == '\n')
                        {
                            output.Append('\n');
                        }
                    }
                    i = stop;
                }
                else if (c == '"' || c == '\'')
                {
                    i = SkipLiteral(source, i, output);
                }
                else
                {
                    output.Append(c);
                    i++;
                }
            }
            return output.ToString();
        }

        private static int SkipLiteral(string source, int start, StringBuilder output)
        {
            // Prefix characters immediately before the quote: '$' marks
            // interpolation, '@' marks verbatim.
            var dollars = 0;
            var verbatim = false;
            var prefix = start;
            while (prefix > 0 && (source[prefix - 1] == '$' || source[prefix - 1] == '@'))
            {
                prefix--;
                if (source[prefix] == '$')
                {
                    dollars++;
                }
                else
                {
                    verbatim = true;
                }
            }
            // Raw string literal: a run of three or more quotes.
            if (source[start] == '"' && start + 2 < source.Length &&
                source[start + 1] == '"' && source[start + 2] == '"')
            {
                var run = start;
                while (run < source.Length && source[run] == '"')
                {
                    run++;
                }
                var closing = new string('"', run - start);
                var end = source.IndexOf(closing, run, StringComparison.Ordinal);
                return end < 0 ? source.Length : end + (run - start);
            }
            var quote = source[start];
            var interpolated = dollars > 0;
            var j = start + 1;
            var braceDepth = 0;
            while (j < source.Length)
            {
                var ch = source[j];
                if (braceDepth == 0)
                {
                    if (!verbatim && ch == '\\')
                    {
                        j += 2;
                        continue;
                    }
                    if (interpolated && ch == '{')
                    {
                        if (j + 1 < source.Length && source[j + 1] == '{')
                        {
                            j += 2; // '{{' literal escape
                            continue;
                        }
                        braceDepth = 1;
                        output.Append(' ');
                        j++;
                        continue;
                    }
                    if (interpolated && ch == '}' &&
                        j + 1 < source.Length && source[j + 1] == '}')
                    {
                        j += 2; // '}}' literal escape
                        continue;
                    }
                    if (ch == quote)
                    {
                        if (verbatim && quote == '"' &&
                            j + 1 < source.Length && source[j + 1] == '"')
                        {
                            j += 2; // '""' escape inside a verbatim string
                            continue;
                        }
                        return j + 1;
                    }
                    if (!verbatim && ch == '\n')
                    {
                        return j;
                    }
                    j++;
                }
                else
                {
                    // Inside an interpolation hole the content is code:
                    // keep it so a Graph Toolkit reference there is seen.
                    if (ch == '"' || ch == '\'')
                    {
                        j = SkipLiteral(source, j, output);
                        continue;
                    }
                    if (ch == '{')
                    {
                        braceDepth++;
                    }
                    else if (ch == '}')
                    {
                        braceDepth--;
                        if (braceDepth == 0)
                        {
                            j++;
                            continue;
                        }
                    }
                    output.Append(ch);
                    j++;
                }
            }
            return j;
        }

        // A source has a compile-time Graph Toolkit dependency when its code
        // names the Unity.GraphToolkit or OpWeave.GraphToolkit namespaces —
        // through a using directive, an alias, or a qualified member access —
        // or accesses GraphToolkit.<member> unqualified, which resolves to
        // OpWeave.GraphToolkit.<member> by namespace walk-up inside
        // OpWeave.UnityAdapter.Tests. Any residual GraphToolkit identifier
        // (a type or namespace of that name in scope) is treated as a
        // dependency too so the guard fails closed on ambiguous sources.
        private static readonly Regex QualifiedNamespace =
            new Regex(@"\b(?:global::)?(?:Unity|OpWeave)\.GraphToolkit\b",
                RegexOptions.Compiled);
        private static readonly Regex BareMemberAccess =
            new Regex(@"(?<![\w.])GraphToolkit\s*\.", RegexOptions.Compiled);
        private static readonly Regex ResidualIdentifier =
            new Regex(@"\bGraphToolkit\b", RegexOptions.Compiled);

        internal static bool SourceHasGraphToolkitDependency(string sourceText)
        {
            var code = StripCommentsAndLiterals(sourceText);
            return QualifiedNamespace.IsMatch(code) ||
                   BareMemberAccess.IsMatch(code) ||
                   ResidualIdentifier.IsMatch(code);
        }

        /// <summary>
        /// Reference names the shared test assembly must never carry:
        /// the gated production assembly, any Unity.GraphToolkit.* module and
        /// the gated test assembly itself.
        /// </summary>
        internal static List<string> ForbiddenReferences(IEnumerable<string> referenceNames)
        {
            return referenceNames
                .Where(name =>
                    string.Equals(name, GatedProductionAssemblyName, StringComparison.Ordinal) ||
                    name.StartsWith("Unity.GraphToolkit", StringComparison.Ordinal) ||
                    string.Equals(name, GatedTestAssemblyName, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Evaluates the gated test assembly's presence/absence constraint:
        /// it must be compiled exactly when the editor is 6000.5 or newer.
        /// Returns a violation message, or null when the pair is conforming.
        /// </summary>
        internal static string? PresenceViolation(bool gatedCompiled, bool gatedCapable)
        {
            if (gatedCapable && !gatedCompiled)
            {
                return GatedTestAssemblyName +
                    " must compile on Unity 6000.5+ but is absent from the compilation set";
            }
            if (!gatedCapable && gatedCompiled)
            {
                return GatedTestAssemblyName +
                    " must self-exclude below Unity 6000.5 (defineConstraints: " +
                    GateConstraint + ") but is compiled";
            }
            return null;
        }

        [Serializable]
        private sealed class AsmdefJson
        {
            public string name = "";
            public string[] references = Array.Empty<string>();
            public string[] includePlatforms = Array.Empty<string>();
            public string[] defineConstraints = Array.Empty<string>();
        }

        private static AsmdefJson ParseAsmdef(string path) =>
            JsonUtility.FromJson<AsmdefJson>(File.ReadAllText(path));

        private static string SharedAsmdefPath()
        {
            var path = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(
                SharedTestAssemblyName);
            Assert.That(path, Is.Not.Null.And.Not.Empty,
                SharedTestAssemblyName + " asmdef path must be resolvable");
            return path!;
        }

        private static string GatedAsmdefPath()
        {
            // The gated asmdef sits in the GraphToolkit/ child directory of
            // the shared test asmdef; derived from the shared path so the
            // check runs on both Editor lines even where the gated assembly
            // does not compile.
            return Path.Combine(
                Path.GetDirectoryName(SharedAsmdefPath())!,
                GatedDirectoryName, GatedAsmdefFileName);
        }

        private static string TestsRootPath() =>
            Path.GetDirectoryName(Path.GetDirectoryName(SharedAsmdefPath())!)!;

        private static CompilationAssembly? FindCompiledAssembly(string name) =>
            CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .FirstOrDefault(assembly => assembly.name == name);

        // ----- structural assertions -----

        [Test]
        public void SharedTestAssembly_HasNoGraphToolkitReference()
        {
            var assembly = AssemblyReferenceInspector.FindAssembly(SharedTestAssemblyName);
            Assert.That(assembly, Is.Not.Null,
                SharedTestAssemblyName + " must be compiled for this check to run");
            var violations = ForbiddenReferences(
                AssemblyReferenceInspector.ReferencedAssemblyNames(assembly!));
            Assert.That(violations, Is.Empty,
                SharedTestAssemblyName + " must not reference Graph Toolkit: " +
                string.Join(", ", violations));

            // Same rule over Unity's compilation assignment: neither the
            // shared assembly's direct asmdef references nor its resolved
            // compiled references may reach a Graph Toolkit DLL. DLL paths
            // are reduced to file names; assembly references already carry
            // simple names — GetFileNameWithoutExtension would corrupt a
            // dotted name ("OpWeave.GraphToolkit" → "OpWeave").
            var compiled = FindCompiledAssembly(SharedTestAssemblyName);
            Assert.That(compiled, Is.Not.Null,
                SharedTestAssemblyName + " must appear in the Editor compilation set");
            var referenceNames = new List<string>();
            foreach (var dllPath in compiled!.compiledAssemblyReferences)
            {
                referenceNames.Add(Path.GetFileNameWithoutExtension(dllPath)!);
            }
            foreach (var reference in compiled.assemblyReferences)
            {
                if (!string.IsNullOrEmpty(reference.name))
                {
                    referenceNames.Add(reference.name);
                }
            }
            var flagged = ForbiddenReferences(referenceNames);
            Assert.That(flagged, Is.Empty,
                SharedTestAssemblyName + " compilation references include Graph Toolkit: " +
                string.Join(", ", flagged));
        }

        [Test]
        public void SharedTestAssembly_ContainsNoGraphToolkitDependentSource()
        {
            var compiled = FindCompiledAssembly(SharedTestAssemblyName);
            Assert.That(compiled, Is.Not.Null,
                SharedTestAssemblyName + " must appear in the Editor compilation set");
            Assert.That(compiled!.sourceFiles, Is.Not.Empty,
                "the source assignment must be non-empty so the scan is not vacuous");
            var violations = new List<string>();
            var scanned = 0;
            foreach (var sourcePath in compiled.sourceFiles)
            {
                if (sourcePath.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(sourcePath))
                {
                    continue;
                }
                scanned++;
                if (SourceHasGraphToolkitDependency(File.ReadAllText(sourcePath)))
                {
                    violations.Add(sourcePath);
                }
            }
            Assert.That(scanned, Is.GreaterThan(0),
                "no readable sources were scanned — the check would pass vacuously");
            Assert.That(violations, Is.Empty,
                "compile-time Graph Toolkit-dependent sources must be assigned to " +
                GatedTestAssemblyName + ": " + string.Join(", ", violations));
        }

        [Test]
        public void GraphToolkitDependentSources_LiveOnlyUnderGatedDirectory()
        {
            // Disk inventory under Tests/: independent of which assembly
            // compiles a source, every compile-time Graph Toolkit-dependent
            // test source must sit in the gated directory. Works on both
            // Editor lines — below 6000.5 the gated sources exist on disk
            // without being compiled.
            var gatedDirectory = Path.GetFullPath(
                Path.GetDirectoryName(GatedAsmdefPath())!);
            var dependent = new List<string>();
            var misplaced = new List<string>();
            var scanned = 0;
            foreach (var path in Directory.GetFiles(
                TestsRootPath(), "*.cs", SearchOption.AllDirectories))
            {
                scanned++;
                if (!SourceHasGraphToolkitDependency(File.ReadAllText(path)))
                {
                    continue;
                }
                dependent.Add(path);
                var directory = Path.GetFullPath(Path.GetDirectoryName(path)!);
                if (!string.Equals(
                    directory, gatedDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    misplaced.Add(path);
                }
            }
            Assert.That(scanned, Is.GreaterThan(0),
                "no readable sources were scanned — the check would pass vacuously");
            Assert.That(dependent, Is.Not.Empty,
                "the inventory must find the gated Graph Toolkit test sources — " +
                "an empty result would pass vacuously");
            Assert.That(misplaced, Is.Empty,
                "every compile-time Graph Toolkit-dependent test source must live " +
                "under Tests/Editor/GraphToolkit/: " + string.Join(", ", misplaced));

            // Where the gated assembly compiles, every dependent source must
            // actually be assigned to it — colocation next to its asmdef is
            // not proof. Below 6000.5 the gated assembly does not compile;
            // GatedTestAssembly_PresenceMatchesEditorLine covers absence.
            var gated = FindCompiledAssembly(GatedTestAssemblyName);
            if (gated is null)
            {
                return;
            }
            var assigned = new HashSet<string>(
                gated.sourceFiles.Select(Path.GetFullPath),
                StringComparer.OrdinalIgnoreCase);
            var unassigned = dependent
                .Where(path => !assigned.Contains(Path.GetFullPath(path)))
                .ToList();
            Assert.That(unassigned, Is.Empty,
                "Graph Toolkit-dependent sources not assigned to " +
                GatedTestAssemblyName + ": " + string.Join(", ", unassigned));
        }

        [Test]
        public void SharedAsmdef_DoesNotReferenceGraphToolkit()
        {
            var asmdef = ParseAsmdef(SharedAsmdefPath());
            var violations = ForbiddenReferences(asmdef.references);
            Assert.That(violations, Is.Empty,
                SharedTestAssemblyName + ".asmdef must not list a Graph Toolkit reference: " +
                string.Join(", ", violations));
        }

        [Test]
        public void GatedTestAssembly_PresenceMatchesEditorLine()
        {
#if UNITY_6000_5_OR_NEWER
            var capable = true;
#else
            var capable = false;
#endif
            var compiled = FindCompiledAssembly(GatedTestAssemblyName) != null ||
                           AssemblyReferenceInspector.FindAssembly(GatedTestAssemblyName) != null;
            var violation = PresenceViolation(compiled, capable);
            Assert.That(violation, Is.Null, violation);
        }

        [Test]
        public void GatedAsmdef_CarriesGateAndRequiredReferences()
        {
            var path = GatedAsmdefPath();
            Assert.That(File.Exists(path), Is.True,
                "the gated test asmdef must exist at " + path);
            var asmdef = ParseAsmdef(path);
            Assert.That(asmdef.name, Is.EqualTo(GatedTestAssemblyName));
            Assert.That(asmdef.includePlatforms,
                Is.EqualTo(new[] { "Editor" }),
                "the gated test assembly must be Editor-only");
            Assert.That(asmdef.defineConstraints,
                Does.Contain(TestConstraint).And.Contain(GateConstraint),
                "the gated test assembly must be gated on " + TestConstraint +
                " and " + GateConstraint);
            Assert.That(asmdef.references,
                Does.Contain(GatedProductionAssemblyName)
                    .And.Contain(SharedTestAssemblyName),
                "the gated test assembly must reference " +
                GatedProductionAssemblyName + " and the shared test assembly");
            Assert.That(asmdef.references, Does.Not.Contain("OpWeave.Testing"),
                "the gated test assembly must not take a false OpWeave.Testing dependency");
        }

        // ----- self-tests proving detection is not vacuous -----

        [Test]
        public void SourceClassifier_DetectsQualifiedAndUsingReferences()
        {
            Assert.That(SourceHasGraphToolkitDependency(
                "using OpWeave.GraphToolkit;\nclass T {}\n"), Is.True);
            Assert.That(SourceHasGraphToolkitDependency(
                "using Unity.GraphToolkit.Editor;\nclass T {}\n"), Is.True);
            Assert.That(SourceHasGraphToolkitDependency(
                "class T { global::OpWeave.GraphToolkit.GraphJsonFile f; }\n"), Is.True);
            Assert.That(SourceHasGraphToolkitDependency(
                "using GT = OpWeave.GraphToolkit.GraphJsonSync;\n"), Is.True);
            Assert.That(SourceHasGraphToolkitDependency(
                "class T { string s = $\"type {typeof(OpWeave.GraphToolkit.GraphJsonFile)}\"; }\n"),
                Is.True, "a reference inside an interpolation hole is still a dependency");
        }

        [Test]
        public void SourceClassifier_DetectsBareGraphToolkitMemberAccess()
        {
            // Inside namespace OpWeave.* a bare GraphToolkit.X access resolves
            // to OpWeave.GraphToolkit.X by namespace walk-up.
            Assert.That(SourceHasGraphToolkitDependency(
                "namespace OpWeave.UnityAdapter.Tests\n{\n" +
                "    class T { GraphToolkit.GraphToolkitRegistry r; }\n}\n"), Is.True);
        }

        [Test]
        public void SourceClassifier_IgnoresStringAndCommentMentions()
        {
            Assert.That(SourceHasGraphToolkitDependency(
                "// OpWeave.GraphToolkit compiles only on Unity 6000.5\n" +
                "class T { string s = \"OpWeave.GraphToolkit\"; }\n"), Is.False);
            Assert.That(SourceHasGraphToolkitDependency(
                "/* using Unity.GraphToolkit.Editor; */\nclass T {}\n"), Is.False);
            Assert.That(SourceHasGraphToolkitDependency(
                "class T { string s = @\"verbatim OpWeave.GraphToolkit\"; }\n"), Is.False);
            Assert.That(SourceHasGraphToolkitDependency(
                "class GraphToolkitExclusionTests { void M() {} }\n"), Is.False,
                "an identifier merely containing GraphToolkit is not a dependency");
        }

        [Test]
        public void ForbiddenReferences_FlagsAndAccepts()
        {
            var flagged = ForbiddenReferences(new[]
            {
                "OpWeave.Core", GatedProductionAssemblyName, "Unity.GraphToolkit.Editor",
            });
            Assert.That(flagged, Is.EquivalentTo(new[]
            {
                GatedProductionAssemblyName, "Unity.GraphToolkit.Editor",
            }));
            Assert.That(ForbiddenReferences(new[]
            {
                "OpWeave.Core", "OpWeave.UnityAdapter", "nunit.framework",
            }), Is.Empty);
        }

        [Test]
        public void PresenceRule_DetectsWrongLineViolations()
        {
            Assert.That(PresenceViolation(gatedCompiled: false, gatedCapable: true),
                Is.Not.Null, "absence on 6000.5+ must be flagged");
            Assert.That(PresenceViolation(gatedCompiled: true, gatedCapable: false),
                Is.Not.Null, "presence below 6000.5 must be flagged");
            Assert.That(PresenceViolation(gatedCompiled: true, gatedCapable: true), Is.Null);
            Assert.That(PresenceViolation(gatedCompiled: false, gatedCapable: false), Is.Null);
        }
    }
}
