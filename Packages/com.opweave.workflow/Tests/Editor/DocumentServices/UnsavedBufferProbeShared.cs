#nullable enable

// T-W5.3-23 probe (lane-neutral shared helpers): the PERSIST-03
// unsaved-buffer recovery design probe (SPEC §H7 item 3, §0.6 SG-17;
// coverage W5.3-R03/W5.3-R05). Everything in this file is measurement
// scaffolding for the evidence document
// docs/research/probes/T-W5.3-23-unsaved-buffer-recovery.md — it ships
// no recovery mechanism and pre-judges no contract decision: every row
// records what the Editor actually did, never what the contract should
// be. Test-only; compiles on every supported Editor so the same rows
// are measured on 6000.0.67f1 (the non-GTK lane) and 6000.5.11f1.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace OpWeave.DocumentServices.Tests
{
    /// <summary>One recorded probe row, written by the EditMode tests and
    /// by the -executeMethod children; the evidence document quotes these
    /// rows verbatim.</summary>
    internal sealed class UbVerdict
    {
        internal UbVerdict(string item, string verdict, string detail)
        {
            Item = item;
            Verdict = verdict;
            Detail = detail;
        }

        internal string Item;
        internal string Verdict;
        internal string Detail;

        public override string ToString() =>
            $"UB {Item}: {Verdict} -- {Detail}";
    }

    /// <summary>Paths, the domain-reload sentinel and the force-recompile
    /// marker every lane-neutral probe share. Probe scratch lives under
    /// <c>Library/OpWeaveUbProbe</c> (project-local, never imported, never
    /// versioned) and temp assets under <c>Assets/OpWeaveUbProbe</c>
    /// (removed after runs). Neither is product data.</summary>
    internal static class Ub
    {
        internal const string SessionStateKey = "OpWeave.UbProbe.SessionBuffer";
        internal const string TempAssetDir = "Assets/OpWeaveUbProbe";
        internal const string ForceReloadScriptPath =
            TempAssetDir + "/UbForceReload.cs";

        internal static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        // The candidate recovery-buffer store under test: the same
        // project-local Library/ convention JsonSaveCoordinator already
        // uses for intent records (Library/OpWeave/jsonsync) — the probe
        // measures its durability, it does not adopt it.
        internal static string LibraryProbeDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveUbProbe");
        internal static string LibraryBufferFile =>
            Path.Combine(LibraryProbeDir, "buffer.bin");

        // The volatile-store candidate under test: Temp/ is wiped on
        // project open — the restart verify measures that directly.
        internal static string TempMarkerFile =>
            Path.Combine(ProjectRoot, "Temp", "ub-probe-marker.bin");

        // The state file the -executeMethod domain-reload flow passes to
        // its post-reload continuation (the Lp pattern): durable across
        // the reload because it lives under Library/.
        internal static string ExecStateFile =>
            Path.Combine(LibraryProbeDir, "exec-reload-state.txt");

        internal static string CheckpointFile(string jobDir) =>
            Path.Combine(jobDir, "checkpoint.json");
        internal static string VerdictFile(string jobDir) =>
            Path.Combine(jobDir, "verdict.txt");
        internal static string FatalFile(string jobDir) =>
            Path.Combine(jobDir, "fatal.txt");

        // The new-domain sentinel: a static reference that can only stay
        // set inside the domain that armed it — its death is the proof a
        // real domain reload was crossed.
        private static object? s_domainSentinel;
        internal static void ArmDomainSentinel() => s_domainSentinel = new object();
        internal static bool DomainSentinelAlive => s_domainSentinel is not null;

        internal static string DescribeEnv() =>
            $"unity={Application.unityVersion} buildGuid={Application.buildGUID} " +
            $"batch={Application.isBatchMode} " +
            $"graphicsDevice={SystemInfo.graphicsDeviceType} " +
            $"os={SystemInfo.operatingSystem} projectRoot={ProjectRoot}";

        internal static void EnsureTempAssetFolder()
        {
            if (!AssetDatabase.IsValidFolder(TempAssetDir))
            {
                AssetDatabase.CreateFolder("Assets", "OpWeaveUbProbe");
            }
        }

        /// <summary>Writes a throwaway .cs file so AssetDatabase.Refresh
        /// triggers a real recompile + domain reload (the Lp/L-06
        /// pattern).</summary>
        internal static void WriteForceReloadScript()
        {
            EnsureTempAssetFolder();
            File.WriteAllText(ForceReloadScriptPath,
                "// UB forced recompile marker; regenerated per run.\n" +
                "internal static class UbForceReload { internal const string Rev = \"" +
                Guid.NewGuid().ToString("N") + "\"; }\n");
        }

        internal static void CleanupTempAssets()
        {
            if (File.Exists(ForceReloadScriptPath) ||
                AssetDatabase.LoadMainAssetAtPath(ForceReloadScriptPath) != null)
            {
                AssetDatabase.DeleteAsset(ForceReloadScriptPath);
            }
            if (AssetDatabase.IsValidFolder(TempAssetDir))
            {
                AssetDatabase.DeleteAsset(TempAssetDir);
            }
        }

        /// <summary>One-line directory census for the residual-evidence
        /// rows: names of immediate entries, or the absent-marker.</summary>
        internal static string Census(string dir)
        {
            if (!Directory.Exists(dir))
            {
                return "<absent>";
            }
            var entries = new List<string>();
            foreach (var f in Directory.GetFiles(dir))
            {
                entries.Add("file=" + Path.GetFileName(f));
            }
            foreach (var d in Directory.GetDirectories(dir))
            {
                entries.Add("dir=" + Path.GetFileName(d));
            }
            return entries.Count == 0 ? "<empty>" : string.Join(",", entries);
        }
    }
}
