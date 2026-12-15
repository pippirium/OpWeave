#nullable enable

// T-W4.6-12 [Edit] tests: the exact-version compatibility matrix's
// foreign-token refusal row (SPEC §G4). The three wait conditions —
// AssetImported, ScriptsCompiled, PackageResolved — each own exactly
// one resumeToken shape; a token another condition wrote is foreign
// input, and every Check must refuse it with ArgumentException rather
// than misjudge it as Pending, Done or Failed. The per-condition
// malformed-member cases live in the conditions' own suites; here the
// six cross-condition pairs pin that a well-formed token of the wrong
// kind is refused too. These are foreign-shape controls only: they do
// not prove Unity-version identity, because another Editor version can
// mint the same JSON shape. The plan/environment identity evidence is
// recorded separately in the matrix. The seam conditions touch no live
// state (the InitialToken test seams arm no capture window), so the
// cases run identically on Unity 6000.0.67f1 and 6000.5.11f1.
using System;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.UnityAdapter;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// [Edit] matrix rows of T-W4.6-12
    /// (local:T-W4.6-12:execution-recovery-matrix-67): cross-condition
    /// resume-token refusal. Each case feeds one condition's
    /// well-formed token to another condition's Check and requires the
    /// documented ArgumentException — a refusal, never a verdict over
    /// state the token does not describe.
    /// </summary>
    internal sealed class Compat67ForeignTokenTests
    {
        private static AssetImportedCondition AssetImported() =>
            new AssetImportedCondition(
                static () => false,
                static _ => null,
                static () => Array.Empty<string>());

        private static ScriptsCompiledCondition ScriptsCompiled() =>
            new ScriptsCompiledCondition(
                static () => false,
                static () => false,
                static () => false,
                static () => 0,
                static () => 0,
                static () => Array.Empty<string>());

        private static PackageResolvedCondition PackageResolved() =>
            new PackageResolvedCondition(
                static _ => null,
                static _ => { },
                static () => false,
                static () => false,
                static () =>
                    Array.Empty<PackageResolvedCondition.RegisteredPackage>());

        private static JsonValue AssetImportedToken() =>
            AssetImportedCondition.InitialToken(
                new[] { "Assets/compat67/dummy.asset" });

        private static JsonValue ScriptsCompiledToken() =>
            ScriptsCompiledCondition.InitialToken(reloadCount: 0, compileCount: 0);

        private static JsonValue PackageResolvedToken() =>
            PackageResolvedCondition.InitialToken(
                "com.example.pkg@1.0.0", expectPresent: true,
                requestSlot: null, name: "com.example.pkg");

        [Test]
        public void AssetImportedRefusesScriptsCompiledToken()
        {
            Assert.Throws<ArgumentException>(
                () => AssetImported().Check(ScriptsCompiledToken()));
        }

        [Test]
        public void AssetImportedRefusesPackageResolvedToken()
        {
            Assert.Throws<ArgumentException>(
                () => AssetImported().Check(PackageResolvedToken()));
        }

        [Test]
        public void ScriptsCompiledRefusesAssetImportedToken()
        {
            Assert.Throws<ArgumentException>(
                () => ScriptsCompiled().Check(AssetImportedToken()));
        }

        [Test]
        public void ScriptsCompiledRefusesPackageResolvedToken()
        {
            Assert.Throws<ArgumentException>(
                () => ScriptsCompiled().Check(PackageResolvedToken()));
        }

        [Test]
        public void PackageResolvedRefusesAssetImportedToken()
        {
            Assert.Throws<ArgumentException>(
                () => PackageResolved().Check(AssetImportedToken()));
        }

        [Test]
        public void PackageResolvedRefusesScriptsCompiledToken()
        {
            Assert.Throws<ArgumentException>(
                () => PackageResolved().Check(ScriptsCompiledToken()));
        }
    }
}
