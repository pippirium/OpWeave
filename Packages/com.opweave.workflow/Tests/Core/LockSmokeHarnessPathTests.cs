#nullable enable
// T-W1.7-09 [Core] tests — local:T-W1.7-09:locksmoke-path-walk.
//
// Focused coverage for the LockSmokeHarness helper-project path walk:
// the 6000.0 research classified seven lock/json-save smoke failures as
// this harness defect — a relative CallerFilePath-derived start such as
// "." throws ArgumentException in Path.GetDirectoryName on the
// legacy/Framework-profile BCL before the AppContext/current-directory
// candidates are tried. The fixed walk normalizes every start with
// Path.GetFullPath inside a narrow failure guard, skips unusable
// starts, climbs with Directory.GetParent to the filesystem root,
// probes only dotnet/OpWeave.LockSmoke/OpWeave.LockSmoke.csproj per
// level and de-duplicates normalized starts.
//
// The scratch trees are exact-SHA-export-shaped:
// <tree>/Packages/com.opweave.workflow marks the repository-shaped root
// a start belongs to and <tree>/dotnet/OpWeave.LockSmoke/ is its own
// helper — an export resolves that helper, and a helper-less export
// returns null rather than borrowing an enclosing mutable checkout's.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// local:T-W1.7-09:locksmoke-path-walk — harness-level path
    /// normalization/traversal tests for FindHelperProject in both the
    /// dotnet and Unity runtimes: relative, mixed-separator, deep,
    /// invalid and export-shaped starts; root termination; no
    /// mutable-checkout fallback.
    /// </summary>
    internal sealed class LockSmokeHarnessPathTests
    {
        private string _root = null!;
        private string _originalCwd = null!;

        [SetUp]
        public void SetUp()
        {
            _originalCwd = Directory.GetCurrentDirectory();
            _root = Path.Combine(
                Path.GetTempPath(),
                "OpWeave.LockSmokePath." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.SetCurrentDirectory(_originalCwd);
            LockSmokeHarness.DeleteLockRoot(_root);
        }

        // ── export-shaped fixtures ────────────────────────────────────

        // An exact-SHA-export-shaped tree: the Packages/com.opweave.workflow
        // marker that identifies the tree root a start belongs to, the
        // Tests/Core directory a CallerFilePath start sits in, and
        // optionally the tree's own dotnet helper project.
        private static string MakeExportShapedTree(string tree, bool withHelper)
        {
            var start = Path.Combine(
                tree, "Packages", "com.opweave.workflow", "Tests", "Core");
            Directory.CreateDirectory(start);
            if (withHelper)
            {
                WriteHelperProject(tree);
            }
            return start;
        }

        private static string WriteHelperProject(string tree)
        {
            var dir = Path.Combine(tree, "dotnet", "OpWeave.LockSmoke");
            Directory.CreateDirectory(dir);
            var csproj = Path.Combine(dir, "OpWeave.LockSmoke.csproj");
            File.WriteAllText(csproj, "<Project />");
            return csproj;
        }

        private static string HelperProjectIn(string tree) =>
            Path.Combine(
                tree, "dotnet", "OpWeave.LockSmoke", "OpWeave.LockSmoke.csproj");

        // A directory that sits outside every repository-shaped tree
        // containing the temp path. owc unity-run pins TEMP/TMP inside
        // the run root, which is itself repository-shaped, so a start
        // under Path.GetTempPath() is inside the tested tree — the walk
        // resolves that tree's own helper instead of running out (H-4).
        // The outermost tree root is located with the same
        // Packages/com.opweave.workflow marker the walk uses; a fresh,
        // never-created sibling below that root's parent is returned
        // purely as a probe path — nothing is created there, so no
        // write lands outside the run root.
        private static string OutsideTreeBase()
        {
            var temp = Path.GetFullPath(Path.GetTempPath());
            string? outermost = null;
            for (string? level = temp;
                level is not null;
                level = Directory.GetParent(level)?.FullName)
            {
                if (Directory.Exists(Path.Combine(
                    level, "Packages", "com.opweave.workflow")))
                {
                    outermost = level;
                }
            }
            var parent = outermost is null
                ? temp
                : (Directory.GetParent(outermost)?.FullName ??
                    Path.GetPathRoot(temp)!);
            return Path.Combine(
                parent,
                "OpWeave.LockSmokePath.Outside." +
                    Guid.NewGuid().ToString("N"));
        }

        // ── relative and mixed-separator starts ───────────────────────

        // The "." start — the CallerFilePath relative shape that threw
        // ArgumentException under the Framework-profile BCL — normalizes
        // against the current directory and resolves the tree's own
        // helper.
        [Test]
        public void RelativeDotStart_NormalizesAndFindsTheTreeHelper()
        {
            var export = Path.Combine(_root, "export");
            MakeExportShapedTree(export, withHelper: true);
            Directory.SetCurrentDirectory(export);
            try
            {
                Assert.AreEqual(
                    HelperProjectIn(Directory.GetCurrentDirectory()),
                    LockSmokeHarness.FindHelperProject(new string?[] { "." }));
            }
            finally
            {
                Directory.SetCurrentDirectory(_originalCwd);
            }
        }

        // A relative start below the tree root — the form a relative
        // CallerFilePath takes — normalizes to the export's own tree.
        [Test]
        public void RelativePackagePathStart_FindsTheTreeHelper()
        {
            var export = Path.Combine(_root, "export");
            MakeExportShapedTree(export, withHelper: true);
            Directory.SetCurrentDirectory(export);
            try
            {
                var found = LockSmokeHarness.FindHelperProject(new string?[]
                {
                    Path.Combine(
                        "Packages", "com.opweave.workflow", "Tests", "Core"),
                });
                Assert.AreEqual(
                    HelperProjectIn(Directory.GetCurrentDirectory()), found);
            }
            finally
            {
                Directory.SetCurrentDirectory(_originalCwd);
            }
        }

        // Mixed directory separators and dot/dot-dot segments normalize
        // to the same absolute path — the walk still resolves the tree
        // helper.
        [Test]
        public void MixedSeparatorsAndDotSegments_FindTheTreeHelper()
        {
            var export = Path.Combine(_root, "export");
            MakeExportShapedTree(export, withHelper: true);
            var sep = Path.DirectorySeparatorChar;
            var alt = Path.AltDirectorySeparatorChar;
            var mixed = export + sep + "Packages" + alt + "com.opweave.workflow" +
                sep + "Tests" + alt + "." + sep + "Core" + alt + "x" + sep + "..";
            Assert.AreEqual(
                HelperProjectIn(export),
                LockSmokeHarness.FindHelperProject(new string?[] { mixed }));
        }

        // ── walk bounds ───────────────────────────────────────────────

        // A start deeper below the tree root than the old ten-level cap:
        // the walk climbs until the tree's own root instead of giving up.
        [Test]
        public void DeepStartBeyondTheOldWalkLimit_FindsTheTreeHelper()
        {
            var export = Path.Combine(_root, "export");
            MakeExportShapedTree(export, withHelper: true);
            var start = export;
            for (var i = 0; i < 14; i++)
            {
                start = Path.Combine(start, "d" + i);
            }
            Directory.CreateDirectory(start);
            Assert.AreEqual(
                HelperProjectIn(export),
                LockSmokeHarness.FindHelperProject(new string?[] { start }));
        }

        // A start inside no repository-shaped tree climbs to the
        // filesystem root and returns null — no exception escapes the
        // walk. The probe start is a never-created path outside the
        // outermost repository-shaped tree containing TEMP (H-4): under
        // owc unity-run, TEMP sits inside the repository-shaped run
        // root, so a start created under Path.GetTempPath() would still
        // belong to the tested tree and resolve its helper.
        [Test]
        public void StartOutsideAnyTree_WalksToRootAndReturnsNull()
        {
            var start = Path.Combine(
                OutsideTreeBase(), "plain", "deep", "dir");
            string? found = "sentinel";
            Assert.DoesNotThrow(
                () => found =
                    LockSmokeHarness.FindHelperProject(new string?[] { start }));
            Assert.IsNull(found);
        }

        // ── unusable starts ───────────────────────────────────────────

        // Empty, whitespace, null and character-invalid starts are
        // skipped — never thrown out of the whole search — and a usable
        // start after them still resolves.
        [Test]
        public void UnusableStarts_AreSkippedWithoutThrowing()
        {
            var export = Path.Combine(_root, "export");
            var start = MakeExportShapedTree(export, withHelper: true);
            string? found = "sentinel";
            Assert.DoesNotThrow(
                () => found = LockSmokeHarness.FindHelperProject(
                    new string?[] { null, "", "   ", "a\0b", "\0", start }));
            Assert.AreEqual(HelperProjectIn(export), found);

            Assert.DoesNotThrow(
                () => found = LockSmokeHarness.FindHelperProject(
                    new string?[] { null, "", "   ", "a\0b" }));
            Assert.IsNull(found);
        }

        // ── export ownership: no mutable-checkout fallback ────────────

        // The tree that owns a start ends its walk: a helper-less export
        // returns null even when an enclosing checkout-shaped tree holds
        // a helper — no silent mutable-checkout fallback.
        [Test]
        public void HelperlessExport_DoesNotFallBackToAnEnclosingCheckout()
        {
            var checkout = Path.Combine(_root, "checkout");
            WriteHelperProject(checkout);
            var export = Path.Combine(checkout, "exports", "abc123");
            var start = MakeExportShapedTree(export, withHelper: false);
            Assert.IsNull(
                LockSmokeHarness.FindHelperProject(new string?[] { start }));
        }

        // An exact-SHA export resolves its own helper — never an
        // enclosing checkout's — when both trees carry one.
        [Test]
        public void ExportWithHelper_ResolvesItsOwnHelper_NotTheEnclosingTree()
        {
            var checkout = Path.Combine(_root, "checkout");
            WriteHelperProject(checkout);
            var export = Path.Combine(checkout, "exports", "abc123");
            var start = MakeExportShapedTree(export, withHelper: true);
            Assert.AreEqual(
                HelperProjectIn(export),
                LockSmokeHarness.FindHelperProject(new string?[] { start }));
        }

        // ── normalization and de-duplication ──────────────────────────

        // Equivalent spellings of one start normalize to a single entry —
        // the same tree is never walked twice.
        [Test]
        public void EquivalentStarts_AreDeduplicatedAfterNormalization()
        {
            var export = Path.Combine(_root, "export");
            var normalized = LockSmokeHarness.NormalizedStarts(new string?[]
            {
                export,
                Path.Combine(export, "sub", ".."),
                export + Path.DirectorySeparatorChar + ".",
            }).ToList();
            Assert.AreEqual(1, normalized.Count);
            Assert.AreEqual(Path.GetFullPath(export), normalized[0]);

            if (Path.DirectorySeparatorChar == '\\')
            {
                Assert.AreEqual(
                    1,
                    LockSmokeHarness.NormalizedStarts(new string?[]
                    {
                        export, export.ToUpperInvariant(),
                    }).Count(),
                    "case-only variants of one start deduplicate on Windows");
            }
        }

        // The real candidate starts — the CallerFilePath-derived one
        // included — never throw out of the search; on the
        // legacy/Framework-profile BCL the "." walk threw
        // ArgumentException before the dotnet/ fallback was tried.
        [Test]
        public void RealCandidateStarts_NeverThrowOutOfTheSearch()
        {
            string? found = "sentinel";
            Assert.DoesNotThrow(
                () => found = LockSmokeHarness.FindHelperProject());
            Assert.IsTrue(
                found is null || File.Exists(found),
                "a found helper project exists on disk");
        }
    }
}
