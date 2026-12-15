#nullable enable
// Shared real-`unity`-CLI transport harness for the OpWeave.Pipeline
// EditMode suites (extracted from CliSmokeAtf01Tests so T-W3.8-03's
// command-matrix, MCP-stdio and UPM-lifecycle fixtures reuse the same
// process plumbing instead of duplicating it). Every member spawns or
// inspects the real external `unity` CLI against THIS running Editor's
// pipeline server — nothing here calls the in-process AgentApi.
//
// CLI facts (L-01): the server auto-starts in batchmode, publishes
// Library/Pipeline/.unity-pipeline-port (port + evalToken), keeps both
// across a domain reload, and the CLI exits EDITOR_NOT_RUNNING during
// the ~0.6 s outage — a retry after the crossing always answers.
//
// This file lives in OpWeave.Pipeline.Tests, which compiles only
// while com.unity.pipeline 0.9.1-exp.1 is installed — the §G0 support
// pin itself.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// Spawned-<c>unity</c>-CLI plumbing shared by every real-transport
    /// EditMode fixture: process run/parse/persist helpers, the
    /// readiness and reload-boundary waits, manifest/lock capture and
    /// restore, and the evidence collector each suite writes under
    /// <c>Library/OpWeaveCliMatrixEvidence/</c>.
    /// </summary>
    internal static class CliTransport
    {
        // ---------- fixture identities ----------

        internal const string PipelinePackage = "com.unity.pipeline";
        internal const string PipelinePinnedVersion = "0.9.1-exp.1";
        internal const string SamplePackage = "com.opweave.sample.operations";
        internal const string SampleRepository =
            "https://github.com/pippirium/OpWeave-Sample-Operations.git";
        // The immutable revision both T-W2.13-02 and T-W3.8-01 verify —
        // a full 40-hex commit SHA, never a moving tag or local clone.
        internal const string SamplePinnedSha =
            "92865779755002c4b928a2d788d55dceddc99c86";
        internal const string SampleEditorAssembly =
            "OpWeave.Sample.Operations.Editor";
        internal const string SampleOperationId = "org.opweave.sample.make_pose";
        internal const string SampleTypeId = "org.opweave.sample.BonePose";

        internal const string OpWeavePackage = "com.opweave.workflow";

        // The 14 SPEC §H1 commands the adapter declares under group
        // opweave — the same list PipelineCommandSurfaceTests pins
        // statically; here it must appear on the real CLI listing.
        internal static readonly string[] s_expectedCommands =
        {
            "search_operations", "describe_operation",
            "search_compatible_operations", "list_types",
            "get_workflow_schema", "list_workflows", "validate_workflow",
            "execute_workflow", "get_run_status", "get_run_logs",
            "list_runs", "cancel_workflow", "migrate_workflow",
            "get_registry_status",
        };

        internal const double WaitTimeoutSec = 240.0;
        internal const double QuietSettleSec = 5.0;
        internal const double RunPollDeadlineSec = 180.0;
        internal const double CliReadyDeadlineSec = 120.0;
        internal const int CliCallTimeoutMs = 90000;

        // SessionState slots that carry values across the reloads the
        // package changes force: the lazily captured com.opweave.workflow
        // tree digest and the installed sample's own workflow body (the
        // package's files are gone in the post-removal domain).
        internal const string TreeDigestKey = "OpWeave.CliSmoke.TreeDigest";
        internal const string SampleWorkflowKey = "OpWeave.CliSmoke.SampleWorkflow";

        // Static, not SessionState: a domain reload drops the whole App
        // Domain, so a plain field IS the reload proof — it reads false
        // again only because the domain really reloaded.
        internal static bool s_domainAlive;

        internal static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        internal static string ManifestPath =>
            Path.Combine(ProjectRoot, "Packages", "manifest.json");

        internal static string LockPath =>
            Path.Combine(ProjectRoot, "Packages", "packages-lock.json");

        internal static string BackupDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveCliSmokeBackup");

        internal static string DescriptorPath =>
            Path.Combine(
                ProjectRoot, "Library", "Pipeline", ".unity-pipeline-port");

        internal static string SampleDependency =>
            SampleRepository + "#" + SamplePinnedSha;

        internal static readonly Encoding s_utf8 = new UTF8Encoding(false);

        // ---------- the spawned `unity` CLI ----------

        internal sealed class CliResult
        {
            internal int ExitCode = -1;
            internal string Stdout = "";
            internal string Stderr = "";
            internal bool TimedOut;

            internal string Describe() =>
                "exit " + ExitCode + (TimedOut ? " (timed out)" : "") +
                "\nstdout: " + Stdout + "\nstderr: " + Stderr;
        }

        // The path the last FindUnityCli resolution selected — the
        // failure diagnostics and the cli-resolution evidence row name
        // it; re-logged once per domain (statics die with the reload,
        // so the log line also proves the resolution re-ran after a
        // crossing).
        internal static string? s_lastResolvedCli;

        // The `unity` CLI executable: the owner-installed WindowsApps
        // app alias is preferred over a general PATH scan, and every
        // candidate that resolves to a Unity *Editor* binary is
        // rejected outright — File.Exists("…\unity.exe") matches the
        // Editor's own Unity.exe case-insensitively inside a Hub
        // Editor installation directory, and spawning THAT answers
        // exit 0 with empty streams after doing nothing the call asked
        // (the w3803-67-r2 failure signature: all nine timeouts in
        // WaitAgentServiceReady with exit 0 and no output). The
        // resolution is explicit so a miss names what was searched and
        // what was refused rather than surfacing as an opaque
        // Process.Start failure.
        internal static string FindUnityCli()
        {
            var candidates = new List<string>();
            var rejected = new List<string>();
            var localAppData =
                Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
            var windowsApps = Path.Combine(
                localAppData, "Microsoft", "WindowsApps");
            if (localAppData.Length != 0)
            {
                candidates.Add(Path.Combine(windowsApps, "unity.exe"));
                candidates.Add(Path.Combine(windowsApps, "unity"));
            }
            var path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(path))
            {
                foreach (var entry in path!.Split(Path.PathSeparator))
                {
                    if (entry.Length != 0)
                    {
                        candidates.Add(Path.Combine(entry, "unity.exe"));
                        candidates.Add(Path.Combine(entry, "unity"));
                    }
                }
            }
            foreach (var candidate in candidates)
            {
                try
                {
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }
                    if (IsUnityEditorBinary(candidate))
                    {
                        rejected.Add(candidate);
                        continue;
                    }
                    if (!string.Equals(
                            candidate, s_lastResolvedCli,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        s_lastResolvedCli = candidate;
                        UnityEngine.Debug.Log(
                            "[CliTransport] resolved the external " +
                            "`unity` CLI at " + candidate +
                            (rejected.Count == 0
                                ? ""
                                : " (rejected Editor binaries: " +
                                    string.Join(" | ", rejected) + ")"));
                    }
                    return candidate;
                }
                catch (Exception)
                {
                    // An unreadable PATH entry is skipped, not fatal.
                }
            }
            Assert.Fail(
                "the `unity` CLI executable was not found — searched " +
                (localAppData.Length != 0 ? windowsApps + " then " : "") +
                "PATH in order" +
                (rejected.Count == 0
                    ? ""
                    : "; rejected Unity Editor binaries: " +
                        string.Join(" | ", rejected)) +
                " — the external CLI (never the Editor's own " +
                "Unity.exe) is a required part of the " +
                "local:T-W3.8-02 acceptance environment " +
                "(SPEC §T.1 G-06)");
            throw new InvalidOperationException("unreachable");
        }

        // True when a candidate path is a Unity *Editor* binary, which
        // is never the external CLI: a file under a Unity Hub managed
        // install tree (…\Unity\Hub\Editor\<version>\Editor\Unity.exe),
        // or a file whose version resource names the Editor
        // (FileDescription "Unity Editor" — the CLI's own binary and
        // the WindowsApps app-alias shim carry no such marker). The
        // two checks cover each other's blind spots: the layout test
        // works when the version resource is unreadable (the app-alias
        // reparse point reports none), and the resource test catches a
        // non-Hub Editor install.
        internal static bool IsUnityEditorBinary(string path)
        {
            if (path.Replace('/', '\\').IndexOf(
                    @"\hub\editor\",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            try
            {
                var description =
                    FileVersionInfo.GetVersionInfo(path).FileDescription ?? "";
                if (description.IndexOf(
                        "editor", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // The version resource is the secondary check — an
                // unreadable one leaves the path-layout verdict.
            }
            return false;
        }

        // Spawns `unity` with the global non-interactive/JSON flags plus
        // <paramref name="arguments"/>, pumps Editor frames while it runs
        // (a blocking WaitForExit would starve the main-thread commands
        // the call itself invokes), and returns the captured streams.
        internal static IEnumerator RunCli(
            CliResult result, int timeoutMs, params string[] arguments)
        {
            var cli = FindUnityCli();
            var psi = new ProcessStartInfo(cli)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.StandardOutputEncoding = s_utf8;
            psi.StandardErrorEncoding = s_utf8;
            psi.Environment["UNITY_NON_INTERACTIVE"] = "1";
            psi.Environment["UNITY_FORMAT"] = "json";
            psi.ArgumentList.Add("command");
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--no-banner");
            psi.ArgumentList.Add("--non-interactive");
            psi.ArgumentList.Add("--quiet");
            psi.ArgumentList.Add("--color");
            psi.ArgumentList.Add("never");
            psi.ArgumentList.Add("--project-path");
            psi.ArgumentList.Add(ProjectRoot);
            // A null element passes the Add unremarked and detonates
            // inside Process.Start's PasteArguments.AppendArgument —
            // the signature of a pre-reload local consumed after a
            // WaitForDomainReload crossing. Assert first so a future
            // miss names the index instead of a framework NRE.
            for (var index = 0; index < arguments.Length; index++)
            {
                Assert.That(
                    arguments[index], Is.Not.Null,
                    "the `unity` CLI argument at index " + index +
                    " is null" +
                    (index > 0
                        ? " (the value after " + arguments[index - 1] + ")"
                        : ""));
                psi.ArgumentList.Add(arguments[index]);
            }
            var process = Process.Start(psi)!;
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var deadline =
                    EditorApplication.timeSinceStartup + timeoutMs / 1000.0;
                while (!process.HasExited &&
                       EditorApplication.timeSinceStartup < deadline)
                {
                    yield return null;
                }
                if (!process.HasExited)
                {
                    result.TimedOut = true;
                    try { process.Kill(); }
                    catch (Exception) { /* already gone */ }
                    process.WaitForExit(15000);
                }
                if (process.HasExited)
                {
                    result.ExitCode = process.ExitCode;
                }
                // A closed pipe completes the read promptly even when
                // the task has not yet been observed — bound the drain
                // so a wedged child can never hang the fixture.
                result.Stdout =
                    stdout.Wait(10000) ? stdout.Result : "";
                result.Stderr =
                    stderr.Wait(10000) ? stderr.Result : "";
            }
            finally
            {
                process.Dispose();
            }
        }

        // The CLI's --json envelope {success, command, data, errors,
        // warnings}: the first '{' onward parses as one object — the
        // human-format banner and telemetry line precede it only when
        // --json is absent. A body that does not parse is a corrupted
        // transport (a foreign write interleaved inside the spawned
        // process's stdout stream — the emitted wire object is a pure
        // JToken tree and can never produce an unquoted token), so the
        // raw capture is persisted to an artifact file before the
        // failure is raised: the next reader needs the bytes, not just
        // the parse error.
        internal static JObject CliJson(CliResult result, string what)
        {
            var brace = result.Stdout.IndexOf('{');
            Assert.That(brace, Is.GreaterThanOrEqualTo(0),
                what + ": the CLI printed no JSON body — " +
                result.Describe());
            try
            {
                return JObject.Parse(result.Stdout.Substring(brace));
            }
            catch (Newtonsoft.Json.JsonException parse)
            {
                var artifact = PersistCliArtifact(result, what);
                Assert.Fail(
                    what + ": the CLI stdout is not parseable JSON (" +
                    parse.Message + ") — raw capture persisted at " +
                    artifact + " — " + result.Describe());
                throw new InvalidOperationException("unreachable");
            }
        }

        // How many process invocations a read-only CLI call may make
        // before an unparseable body fails the test. The corruption this
        // absorbs lands at a different byte each time — a transient
        // transport defect, never a deterministic emission — so a fresh
        // capture parses clean, while a hypothetical deterministic
        // defect fails all attempts and every capture is persisted as
        // evidence. Mutating calls (package add/remove,
        // execute_workflow, cancel_workflow) never take this path: a
        // retry whose corrupted reply still applied the change would
        // apply it twice.
        internal const int CliReadOnlyAttempts = 3;

        internal static string ArtifactDir =>
            Path.Combine(
                ProjectRoot, "Library", "OpWeaveCliSmokeArtifacts");

        internal static int s_cliArtifactSeq;

        // Writes one corrupted capture — exit code, full stdout and
        // stderr — under Library/OpWeaveCliSmokeArtifacts/ (the
        // project's own scratch area, Git-ignored like the sibling
        // backup directory) and returns the path for the failure
        // message. A pass cleans nothing: captures that preceded a
        // retry that then succeeded stay as transport-defect evidence.
        internal static string PersistCliArtifact(CliResult result, string what)
        {
            try
            {
                Directory.CreateDirectory(ArtifactDir);
                var path = Path.Combine(
                    ArtifactDir,
                    "cli-" +
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") +
                    "-" + (++s_cliArtifactSeq).ToString("D2") +
                    ".stdout.txt");
                File.WriteAllText(
                    path,
                    "unity command " + what + "\n" + result.Describe(),
                    s_utf8);
                return path;
            }
            catch (Exception)
            {
                return "<artifact write failed>";
            }
        }

        // The read-only variant of <see cref="RunCli"/>: when the body
        // the CLI printed does not parse, the call is re-issued — a
        // transient interleave corrupts a fresh capture at a different
        // byte, so the retry returns clean output. Each unparseable
        // capture is persisted before the next attempt; after
        // <see cref="CliReadOnlyAttempts"/> attempts the last result is
        // handed back for <see cref="CliJson"/> to report. A timed-out
        // or JSON-less reply is not retried — only the corrupt-body
        // signature is a transport artifact.
        internal static IEnumerator RunCliReadOnly(
            CliResult result, int timeoutMs, params string[] arguments)
        {
            for (var attempt = 1;; attempt++)
            {
                yield return RunCli(result, timeoutMs, arguments);
                var brace = result.Stdout.IndexOf('{');
                var parseable = false;
                if (brace >= 0)
                {
                    try
                    {
                        JObject.Parse(result.Stdout.Substring(brace));
                        parseable = true;
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        parseable = false;
                    }
                }
                if (parseable || result.TimedOut || brace < 0 ||
                    attempt >= CliReadOnlyAttempts)
                {
                    yield break;
                }
                PersistCliArtifact(
                    result, string.Join(" ", arguments));
                yield return null;
            }
        }

        internal static void AssertCliSucceeded(
            CliResult result, JObject envelope, string what)
        {
            Assert.That(result.TimedOut, Is.False,
                what + ": the `unity` CLI call timed out — " +
                result.Describe());
            Assert.That(envelope["success"]?.Value<bool>(), Is.True,
                what + ": the CLI call failed — " + result.Describe());
        }

        // The AgentApiResponse {ok, data, errors, warnings} the command
        // handler returned — wherever the exec result nests it inside
        // the CLI envelope (as data.result or directly), the object
        // carrying a boolean "ok" IS the response envelope.
        internal static JObject AgentEnvelope(JObject root)
        {
            if (root["ok"] is JValue { Type: JTokenType.Boolean })
            {
                return root;
            }
            foreach (var token in root.Descendants().OfType<JObject>())
            {
                if (token["ok"] is JValue { Type: JTokenType.Boolean })
                {
                    return token;
                }
            }
            throw new InvalidOperationException(
                "no AgentApi envelope ({ok:...}) inside the CLI reply: " +
                root.ToString(Newtonsoft.Json.Formatting.None));
        }

        internal static JObject AgentData(JObject root)
        {
            var envelope = AgentEnvelope(root);
            var data = envelope["data"] as JObject;
            Assert.That(data, Is.Not.Null,
                "the AgentApi envelope carries no data object: " +
                envelope.ToString(Newtonsoft.Json.Formatting.None));
            return data!;
        }

        internal static string DescribeEnvelopeErrors(JObject envelope) =>
            string.Join(
                "; ",
                ((envelope["errors"] as JArray) ?? new JArray())
                    .Select(e => (string?)e["code"] + " " + (string?)e["message"]));

        // SPEC §H2 item 5: the OW-API-* request-shape/misuse family is
        // lifted out of the normal command result into Pipeline's error
        // channel — the CLI reply is then {success:false, errors:[…]}
        // with errors[i].code "COMMAND_FAILED" and the exec error
        // details carrying "Command '<name>' failed: " plus the
        // serialized {ok:false} AgentApiResponse verbatim. Recover the
        // embedded envelope exactly as the At01 fixture's ExecEnvelope
        // does on the raw HTTP wire: the first '{' inside an error
        // entry's string members parses as the envelope. Returns null
        // when no error entry embeds an {ok:...} object.
        internal static JObject? LiftedAgentEnvelope(JObject cliJson)
        {
            if (cliJson["errors"] is not JArray errors)
            {
                return null;
            }
            foreach (var error in errors.OfType<JObject>())
            {
                foreach (var property in error.Properties())
                {
                    if (property.Value is not JValue
                        { Type: JTokenType.String } value)
                    {
                        continue;
                    }
                    var text = (string?)value;
                    var start = text?.IndexOf('{') ?? -1;
                    if (start < 0)
                    {
                        continue;
                    }
                    try
                    {
                        var embedded = JObject.Parse(text!.Substring(start));
                        if (embedded["ok"] is JValue
                            { Type: JTokenType.Boolean })
                        {
                            return embedded;
                        }
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        // Not an embedded JSON object — keep scanning.
                    }
                }
            }
            return null;
        }

        // Whether the CLI-level error channel is the lifted §H2 item 5
        // shape: success:false with a COMMAND_FAILED entry — the signal
        // that the OW-API-* refusal left as an exec error instead of a
        // normal {ok:false} result.
        internal static bool IsLiftedChannel(JObject cliJson) =>
            cliJson["success"]?.Value<bool>() == false &&
            ((cliJson["errors"] as JArray) ?? new JArray())
                .OfType<JObject>()
                .Any(e => (string?)e["code"] == "COMMAND_FAILED");

        // ---------- Editor-side environment helpers ----------

        internal static bool PackageInstalled(string name)
        {
            try
            {
                return PackageInfo.FindForPackageName(name) is not null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool AssemblyLoaded(string name) =>
            AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => a.GetName().Name == name);

        internal static JObject? LockEntry()
        {
            if (!File.Exists(LockPath))
            {
                return null;
            }
            try
            {
                var root = JObject.Parse(File.ReadAllText(LockPath));
                return root["dependencies"]?[SamplePackage] as JObject;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // One SHA-256 over the sorted relative paths and content hashes
        // of every file under the com.opweave.workflow package root —
        // the §T.2 "Core unchanged" evidence, held in SessionState so it
        // survives the reloads this suite forces.
        internal static string OpWeaveTreeDigest()
        {
            var info = PackageInfo.FindForPackageName(OpWeavePackage);
            Assert.That(info, Is.Not.Null,
                "the com.opweave.workflow package must resolve for the " +
                "tree digest");
            var root = Path.GetFullPath(info!.resolvedPath);
            var lines = new StringBuilder();
            var files = Directory.GetFiles(
                root, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                var relative = file.Substring(root.Length)
                    .TrimStart(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar)
                    .Replace('\\', '/');
                lines.Append(relative)
                    .Append(' ')
                    .Append(Sha256Hex(File.ReadAllBytes(file)))
                    .Append('\n');
            }
            return Sha256Hex(s_utf8.GetBytes(lines.ToString()));
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var text = new StringBuilder(64);
                foreach (var b in sha.ComputeHash(bytes))
                {
                    text.Append(b.ToString("x2"));
                }
                return text.ToString();
            }
        }

        // ---------- manifest / lock byte capture and restore ----------

        internal static byte[]? ReadBytesOrNull(string path) =>
            File.Exists(path) ? File.ReadAllBytes(path) : null;

        internal static void CaptureOriginal()
        {
            Directory.CreateDirectory(BackupDir);
            var manifest = File.ReadAllBytes(ManifestPath);
            var lockBytes = ReadBytesOrNull(LockPath);
            File.WriteAllBytes(
                Path.Combine(BackupDir, "orig-manifest.json"), manifest);
            var lockBackup = Path.Combine(BackupDir, "orig-packages-lock.json");
            if (lockBytes is not null)
            {
                File.WriteAllBytes(lockBackup, lockBytes);
            }
            else if (File.Exists(lockBackup))
            {
                File.Delete(lockBackup);
            }
        }

        internal static bool ProjectMatchesOriginal()
        {
            var manifestBackup =
                Path.Combine(BackupDir, "orig-manifest.json");
            if (!File.Exists(manifestBackup))
            {
                return false;
            }
            if (!File.ReadAllBytes(manifestBackup)
                    .SequenceEqual(ReadBytesOrNull(ManifestPath) ??
                        Array.Empty<byte>()))
            {
                return false;
            }
            var lockBackup =
                Path.Combine(BackupDir, "orig-packages-lock.json");
            var capturedLock = File.Exists(lockBackup)
                ? File.ReadAllBytes(lockBackup)
                : null;
            var currentLock = ReadBytesOrNull(LockPath);
            return capturedLock is null
                ? currentLock is null
                : currentLock is not null &&
                    capturedLock.SequenceEqual(currentLock);
        }

        // Byte-for-byte restore of the project's package state, then a
        // resolve when the bytes actually moved — the pending reload is
        // crossed by the caller at the sanctioned boundary.
        internal static void RestoreOriginalSync()
        {
            var manifestBackup =
                Path.Combine(BackupDir, "orig-manifest.json");
            if (!File.Exists(manifestBackup))
            {
                return;
            }
            var changed = false;
            var manifest = File.ReadAllBytes(manifestBackup);
            if (!manifest.SequenceEqual(
                    ReadBytesOrNull(ManifestPath) ?? Array.Empty<byte>()))
            {
                File.WriteAllBytes(ManifestPath, manifest);
                changed = true;
            }
            var lockBackup =
                Path.Combine(BackupDir, "orig-packages-lock.json");
            var capturedLock = File.Exists(lockBackup)
                ? File.ReadAllBytes(lockBackup)
                : null;
            var currentLock = ReadBytesOrNull(LockPath);
            if (capturedLock is null && currentLock is not null)
            {
                try { File.Delete(LockPath); }
                catch (Exception) { /* a held file stays for settle */ }
                changed = true;
            }
            else if (capturedLock is not null &&
                     (currentLock is null ||
                      !capturedLock.SequenceEqual(currentLock)))
            {
                File.WriteAllBytes(LockPath, capturedLock);
                changed = true;
            }
            if (changed)
            {
                try { Client.Resolve(); }
                catch (Exception) { /* a partial restore still settles */ }
            }
        }

        // The fixture is settled only once the bytes match AND the
        // sample's Editor assembly is unloaded — the removal's pending
        // reload must be crossed, not just resolved (T-W2.13-02's
        // settled-restore rule).
        internal static bool SampleFullyRemoved() =>
            !AssemblyLoaded(SampleEditorAssembly);

        internal static void DeleteBackupDir()
        {
            if (Directory.Exists(BackupDir))
            {
                try { Directory.Delete(BackupDir, recursive: true); }
                catch (Exception) { /* a held file is left */ }
            }
        }

        // ---------- bounded waits ----------

        internal static IEnumerator WaitUntil(Func<bool> condition)
        {
            var deadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (!condition() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
        }

        // The compile/import quiet window — an install's compile may
        // still be running when its request completes, so let any
        // in-flight work settle first. A quiet spell alone does NOT
        // prove a reload is armed: the package can register before its
        // import and compile are queued (isCompiling false, nothing
        // requested), and in that deferred state this heuristic ends
        // on a domain where WaitForDomainReload.Perform would throw.
        // The pending proof below is what arms the crossing.
        internal static IEnumerator QuietSettle()
        {
            var deadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            var quietAt = -1.0;
            while (EditorApplication.timeSinceStartup < deadline)
            {
                if (EditorApplication.isCompiling ||
                    EditorApplication.isUpdating)
                {
                    quietAt = EditorApplication.timeSinceStartup +
                        QuietSettleSec;
                }
                else if (quietAt >= 0.0 &&
                         EditorApplication.timeSinceStartup >= quietAt)
                {
                    break;
                }
                else if (quietAt < 0.0)
                {
                    quietAt = EditorApplication.timeSinceStartup +
                        QuietSettleSec;
                }
                yield return null;
            }
        }

        // The pending-request flag WaitForDomainReload.Perform polls —
        // the same proof PackageAddUpmTests arms its crossings on.
        // Unity exposes it only to its own test framework
        // (InternalEditorUtility is an internal class), so the wait
        // reaches it through reflection. A reload already armed behind
        // the runner's reload lock surfaces here while isCompiling is
        // false, which is exactly the deferred state the quiet window
        // misses. The probe's shape is proven once in OneTimeSetUp: a
        // Unity version without it fails the fixture outright — there
        // is no isCompiling-only fallback.
        internal const string ScriptReloadProbeType =
            "UnityEditorInternal.InternalEditorUtility";
        internal const string ScriptReloadProbeMethod =
            "IsScriptReloadRequested";

        internal static readonly MethodInfo? s_scriptReloadRequested =
            typeof(EditorApplication).Assembly
                .GetType(ScriptReloadProbeType)
                ?.GetMethod(
                    ScriptReloadProbeMethod,
                    BindingFlags.Static |
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);

        // Non-null and shaped as OneTimeSetUp proved — the fixture does
        // not run at all on a Unity version whose probe is absent.
        internal static bool ScriptReloadRequested() =>
            (bool)s_scriptReloadRequested!.Invoke(null, null)!;

        internal static bool ReloadPending() =>
            ScriptReloadRequested() || EditorApplication.isCompiling;

        // The pending proof WaitForDomainReload needs before it is
        // yielded: its Perform throws the moment neither flag is set,
        // so the instruction may only be armed once a reload is
        // provably queued — a requested script reload, or an
        // in-flight compile that ends in one. Queued imports are
        // flushed about once a second (a synchronous Refresh is also
        // how the package's own compile surfaces). The wait only
        // waits — it never throws and never yields an edit-mode yield
        // instruction, which a nested enumerator is not allowed to
        // yield; the caller checks ReloadPending() afterwards.
        internal static IEnumerator WaitForReloadPending()
        {
            var deadline =
                EditorApplication.timeSinceStartup + WaitTimeoutSec;
            var nextRefreshAt = double.NegativeInfinity;
            while (!ReloadPending() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                if (EditorApplication.timeSinceStartup >= nextRefreshAt)
                {
                    AssetDatabase.Refresh();
                    nextRefreshAt =
                        EditorApplication.timeSinceStartup + 1.0;
                }
                yield return null;
            }
        }

        // The timeout report the WaitForReloadPending callers raise —
        // a timed-out wait means the package change produced no
        // compile, and the message names the one state in which no
        // change could ever have caused a reload.
        internal static string ReloadTimeoutMessage(string what) =>
            "no domain reload became pending within " + WaitTimeoutSec +
            " s of " + what + " (sample Editor assembly " +
            SampleEditorAssembly + " loaded: " +
            AssemblyLoaded(SampleEditorAssembly) + ")";

        // The per-Editor-session resume-owner record behind each body
        // boundary: armed only by this test's own pre-boundary statement
        // and SessionState-mirrored across the reload, so a continuation
        // UTF resumes on a stale enumerator position — one that never
        // ran the arming segment — finds the previous test's mark or
        // none and fails the boundary check closed instead of silently
        // continuing into the post-reload phase. It complements the
        // s_domainAlive sentinel: the sentinel proves a reload
        // happened, the owner mark proves this test armed it.
        internal const string BoundaryOwnerSessionKey =
            "OpWeave.CliSmokeAtf01.boundary-owner";

        internal static string CurrentTestFullName =>
            TestContext.CurrentContext.Test.FullName ??
            TestContext.CurrentContext.Test.Name ?? "unknown";

        internal static void ArmBoundary(string boundaryId) =>
            SessionState.SetString(
                BoundaryOwnerSessionKey,
                CurrentTestFullName + "|" + boundaryId);

        internal static void AssertBoundaryOwned(string boundaryId)
        {
            var owner = SessionState.GetString(BoundaryOwnerSessionKey, "");
            Assert.That(
                owner,
                Is.EqualTo(CurrentTestFullName + "|" + boundaryId),
                "the \"" + boundaryId + "\" reload boundary was not armed by " +
                "this test in this Editor session (armed: \"" + owner +
                "\") — the continuation resumed on a stale position");
        }

        // ---------- pipeline server / Agent service readiness ----------

        // The loopback descriptor the CLI itself reads to find this
        // Editor — present and carrying a port+token means the server
        // published itself; the /api/status readiness check rides the
        // same descriptor (the L-01 wire the CLI consumes).
        internal static bool ServerDescriptorPresent()
        {
            try
            {
                if (!File.Exists(DescriptorPath))
                {
                    return false;
                }
                var descriptor = JObject.Parse(
                    File.ReadAllText(DescriptorPath));
                return descriptor["port"]?.Value<int>() > 0 &&
                    !string.IsNullOrEmpty(
                        descriptor["evalToken"]?.ToString());
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The Agent service readiness check through the real CLI —
        // the wire mirror of the sibling suite's LiveReady()
        // (RegistrySettled() && AgentApiReady()). Answering alone is
        // not enough: get_registry_status returns ok:true even while
        // catalog.Snapshot() is still null — generationId,
        // registryHash and a fresh stale flag ride the data only once
        // a domain-startup build has published, and a Registry-scoped
        // command issued in that gap still hits the
        // MissingRegistrySnapshot refusal. Ready therefore means
        // ok:true AND a published, non-stale snapshot (generationId
        // present, stale false). The only refusal the loop tolerates
        // is OW-API-003 while the domain install is still landing;
        // spawned calls can also hit the ~0.6 s EDITOR_NOT_RUNNING
        // window a reload leaves, so the loop retries inside a
        // bounded window rather than asserting on a single attempt.
        internal static IEnumerator WaitAgentServiceReady()
        {
            var deadline =
                EditorApplication.timeSinceStartup + CliReadyDeadlineSec;
            var last = "";
            while (EditorApplication.timeSinceStartup < deadline)
            {
                if (!ServerDescriptorPresent())
                {
                    last = "no pipeline descriptor yet";
                    yield return null;
                    continue;
                }
                var result = new CliResult();
                yield return RunCli(
                    result, CliCallTimeoutMs,
                    "opweave", "get_registry_status");
                var body = "";
                var brace = result.Stdout.IndexOf('{');
                if (brace >= 0)
                {
                    body = result.Stdout.Substring(brace);
                }
                // OW-API-003 arrives in TWO wire shapes while the
                // install lands: a direct {ok:false,errors:[{code}]}
                // envelope and — more often — the SPEC §H2 item 5
                // lifted shape {success:false,errors:[{code:
                // "COMMAND_FAILED",…,"Command '…' failed:
                // {\"ok\":false,\"errors\":[{\"code\":\"OW-API-003\"…"
                // where the code sits JSON-escaped inside the error
                // details string. A bare unquoted substring matches
                // both without weakening the check — the code token
                // itself is the signal; it can never appear as
                // unrelated payload for this call.
                if (!result.TimedOut && body.Contains("OW-API-003"))
                {
                    last = "OW-API-003 — service install not landed";
                    yield return null;
                    continue;
                }
                JObject? reply = null;
                if (brace >= 0)
                {
                    try { reply = JObject.Parse(body); }
                    catch (Exception) { reply = null; }
                }
                JObject? envelope = null;
                if (reply is not null)
                {
                    try { envelope = AgentEnvelope(reply); }
                    catch (InvalidOperationException) { envelope = null; }
                }
                if (reply is not null &&
                    reply["success"]?.Value<bool>() == true &&
                    envelope is not null &&
                    envelope["ok"]?.Value<bool>() == true)
                {
                    var data = envelope["data"] as JObject;
                    if (data is not null &&
                        !string.IsNullOrEmpty(
                            (string?)data["generationId"]) &&
                        data["stale"]?.Value<bool>() == false)
                    {
                        yield break;
                    }
                    last = "get_registry_status answered ok:true " +
                        "before a snapshot published (no " +
                        "generationId yet, or still stale)";
                }
                else if (envelope is not null &&
                         envelope["ok"]?.Value<bool>() == false)
                {
                    last = DescribeEnvelopeErrors(envelope);
                }
                else
                {
                    last = result.Describe();
                }
                yield return null;
            }
            Assert.Fail(
                "the Agent service never came up behind the CLI: " +
                last);
        }

        // ---------- sample fixture helpers ----------

        // The workflow document the installed sample itself ships under
        // Samples~/Workflows/ — the canonical AT-F01 artifact, found
        // through the installed package's resolved path, never a local
        // substitute. Its body rides SessionState so the post-removal
        // domain can replay the same document against the unregistered
        // Operation.
        internal static string SampleWorkflowBody()
        {
            var cached = SessionState.GetString(SampleWorkflowKey, "");
            if (cached.Length != 0)
            {
                return cached;
            }
            var info = PackageInfo.FindForPackageName(SamplePackage);
            Assert.That(info, Is.Not.Null,
                "the sample package must be installed to read its " +
                "shipped workflow");
            var directory = Path.Combine(
                info!.resolvedPath, "Samples~", "Workflows");
            Assert.That(Directory.Exists(directory), Is.True,
                "the installed sample package ships no " +
                "Samples~/Workflows/: " + directory);
            var files = Directory.GetFiles(directory, "*.opweave.json");
            Array.Sort(files, StringComparer.Ordinal);
            Assert.That(files.Length, Is.GreaterThan(0),
                "the installed sample package ships no *.opweave.json");
            var body = File.ReadAllText(files[0]);
            SessionState.SetString(SampleWorkflowKey, body);
            return body;
        }

        internal static Assembly? FindAssembly(string assemblyName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(
                        assembly.GetName().Name, assemblyName,
                        StringComparison.Ordinal))
                {
                    return assembly;
                }
            }
            return null;
        }
        // Polls get_run_status over the CLI until the Run reaches a
        // decided state. The result rides a box because UnityTest
        // helpers return IEnumerator, not a value — `yield return` the
        // call so Editor frames (and with them the §E8 feed) pump.
        internal sealed class RunStateBox
        {
            internal string State = "";
        }

        // Polls get_run_status until the Run's §E1 state is readable —
        // a just-admitted Run arrives through the §E8 feed the next
        // frames deliver and answers OW-RUN-010 until then. Unlike
        // PollRunToDecided this returns on the FIRST observed state,
        // decided or not — the cancellable-window observation the
        // reload test needs before its cancel lands.
        internal static IEnumerator PollRunStateObserved(
            RunStateBox box, string runId)
        {
            var deadline =
                EditorApplication.timeSinceStartup + RunPollDeadlineSec;
            while (EditorApplication.timeSinceStartup < deadline)
            {
                var poll = new CliResult();
                yield return RunCli(
                    poll, CliCallTimeoutMs,
                    "opweave", "get_run_status",
                    "--runId", runId);
                if (poll.TimedOut)
                {
                    yield return null;
                    continue;
                }
                JObject? body = null;
                var brace = poll.Stdout.IndexOf('{');
                if (brace >= 0)
                {
                    try { body = JObject.Parse(poll.Stdout.Substring(brace)); }
                    catch (Exception) { body = null; }
                }
                JObject? envelope = null;
                if (body is not null)
                {
                    try { envelope = AgentEnvelope(body); }
                    catch (InvalidOperationException) { envelope = null; }
                }
                if (envelope is null)
                {
                    yield return null;
                    continue;
                }
                if (envelope["ok"]?.Value<bool>() != true)
                {
                    var errors =
                        (envelope["errors"] as JArray) ?? new JArray();
                    if (errors.Count == 1 &&
                        (string?)errors[0]!["code"] == "OW-RUN-010")
                    {
                        yield return null;
                        continue;
                    }
                    Assert.Fail(
                        "get_run_status(" + runId + "): " +
                        DescribeEnvelopeErrors(envelope));
                }
                box.State =
                    (string?)(envelope["data"] as JObject)?["state"] ?? "";
                if (box.State.Length != 0)
                {
                    yield break;
                }
                yield return null;
            }
        }

        internal static IEnumerator PollRunToDecided(RunStateBox box, string runId)
        {
            var deadline =
                EditorApplication.timeSinceStartup + RunPollDeadlineSec;
            var decided = new HashSet<string>(StringComparer.Ordinal)
            {
                "succeeded", "failed", "cancelled",
                "needs_review", "awaiting_approval",
            };
            while (EditorApplication.timeSinceStartup < deadline)
            {
                var poll = new CliResult();
                yield return RunCli(
                    poll, CliCallTimeoutMs,
                    "opweave", "get_run_status",
                    "--runId", runId);
                if (poll.TimedOut)
                {
                    yield return null;
                    continue;
                }
                JObject? body = null;
                var brace = poll.Stdout.IndexOf('{');
                if (brace >= 0)
                {
                    try { body = JObject.Parse(poll.Stdout.Substring(brace)); }
                    catch (Exception) { body = null; }
                }
                if (body is null)
                {
                    yield return null;
                    continue;
                }
                JObject? envelope = null;
                try { envelope = AgentEnvelope(body); }
                catch (InvalidOperationException) { envelope = null; }
                if (envelope is null)
                {
                    yield return null;
                    continue;
                }
                // A just-admitted Run arrives through the §E8 feed the
                // next frames deliver; OW-RUN-010 until then.
                if (envelope["ok"]?.Value<bool>() != true)
                {
                    var errors =
                        (envelope["errors"] as JArray) ?? new JArray();
                    if (errors.Count == 1 &&
                        (string?)errors[0]!["code"] == "OW-RUN-010")
                    {
                        yield return null;
                        continue;
                    }
                    Assert.Fail(
                        "get_run_status(" + runId + "): " +
                        DescribeEnvelopeErrors(envelope));
                }
                box.State =
                    (string?)(envelope["data"] as JObject)?["state"] ?? "";
                if (decided.Contains(box.State))
                {
                    yield break;
                }
                yield return null;
            }
        }

        // ---------- transport identity + evidence (T-W3.8-03) ----------

        // The parsed loopback descriptor (Library/Pipeline/.unity-
        // pipeline-port: {"port":N,"evalToken":"..."}). Returned raw so
        // callers can fingerprint it; the evalToken itself must never
        // be written to an artifact or assertion message.
        internal static JObject? ServerDescriptor()
        {
            try
            {
                if (!File.Exists(DescriptorPath))
                {
                    return null;
                }
                return JObject.Parse(File.ReadAllText(DescriptorPath));
            }
            catch (Exception)
            {
                return null;
            }
        }

        // A non-secret fingerprint of the current descriptor —
        // "port=<p>,tokenSha256=<first 8 hex>" — so a test can prove
        // port+token continuity across a domain reload without ever
        // persisting the token. Empty string when no descriptor exists.
        internal static string DescriptorIdentity()
        {
            var descriptor = ServerDescriptor();
            if (descriptor is null)
            {
                return "";
            }
            var port = descriptor["port"]?.Value<int>() ?? 0;
            var token = descriptor["evalToken"]?.ToString() ?? "";
            var hash = token.Length == 0
                ? "none"
                : Sha256Hex(s_utf8.GetBytes(token)).Substring(0, 8);
            return "port=" + port + ",tokenSha256=" + hash;
        }

        /// <summary>
        /// One structured row of real-CLI evidence — the artifact the
        /// verification matrix cites. Persisted under
        /// <c>Library/OpWeaveCliMatrixEvidence/</c> (Library/ is the
        /// sanctioned artifact area, never committed).
        /// </summary>
        internal sealed class CliEvidence
        {
            internal sealed class Row
            {
                internal string Stage = "";
                internal string Invocation = "";
                internal int ExitCode = -1;
                internal bool TimedOut;
                internal bool? Ok;
                internal string[] ErrorCodes = new string[0];
                internal string? RunId;
                internal string Verdict = "";
                internal string Note = "";

                internal JObject ToJson()
                {
                    var o = new JObject
                    {
                        ["stage"] = Stage,
                        ["invocation"] = Invocation,
                        ["exitCode"] = ExitCode,
                        ["timedOut"] = TimedOut,
                        ["verdict"] = Verdict,
                    };
                    if (Ok.HasValue)
                    {
                        o["ok"] = Ok.Value;
                    }
                    if (ErrorCodes.Length != 0)
                    {
                        o["errorCodes"] = new JArray(ErrorCodes);
                    }
                    if (RunId is not null)
                    {
                        o["runId"] = RunId;
                    }
                    if (Note.Length != 0)
                    {
                        o["note"] = Note;
                    }
                    return o;
                }
            }

            internal readonly List<Row> Rows = new List<Row>();

            // Record one spawned-CLI call: its invocation (arguments
            // only — no secrets ever ride argv), exit code, the parsed
            // {ok:...} envelope verdict and any error codes.
            internal Row AddCli(
                string stage,
                string invocation,
                CliResult result,
                JObject? envelope,
                string verdict,
                string? runId = null,
                string note = "")
            {
                var row = new Row
                {
                    Stage = stage,
                    Invocation = invocation,
                    ExitCode = result.ExitCode,
                    TimedOut = result.TimedOut,
                    Verdict = verdict,
                    RunId = runId,
                    Note = note,
                };
                if (envelope is not null)
                {
                    row.Ok = envelope["ok"]?.Value<bool>();
                    var errors = envelope["errors"] as JArray;
                    if (errors is not null)
                    {
                        row.ErrorCodes = errors
                            .Select(e => (string?)e!["code"] ?? "?")
                            .ToArray();
                    }
                }
                Rows.Add(row);
                return row;
            }

            // Record a non-CLI row (descriptor check, reload crossing,
            // lock/manifest byte evidence, MCP stdio step).
            internal Row Add(
                string stage,
                string invocation,
                string verdict,
                string note = "")
            {
                var row = new Row
                {
                    Stage = stage,
                    Invocation = invocation,
                    Verdict = verdict,
                    Note = note,
                };
                Rows.Add(row);
                return row;
            }

            internal string Persist(string name)
            {
                var dir = Path.Combine(
                    ProjectRoot, "Library", "OpWeaveCliMatrixEvidence");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, name + ".json");
                var doc = ToJson();
                doc["evidence"] = name;
                doc["unity"] = Application.unityVersion;
                File.WriteAllText(path, doc.ToString(
                    Newtonsoft.Json.Formatting.Indented));
                return path;
            }

            internal JObject ToJson() =>
                new JObject
                {
                    ["rows"] = new JArray(
                        Rows.Select(r => r.ToJson()).ToArray<object>()),
                };

            // Read a persisted evidence file back into a collector.
            // The reload-boundary pattern: Persist the accumulated rows
            // before `yield return new WaitForDomainReload()` — the
            // crossing rebuilds every local — then Load the file into a
            // fresh collector so later rows join the same artifact.
            internal static CliEvidence Load(string path)
            {
                var restored = new CliEvidence();
                var doc = JObject.Parse(File.ReadAllText(path));
                var rows = doc["rows"] as JArray;
                if (rows is null)
                {
                    return restored;
                }
                foreach (var token in rows)
                {
                    if (token is not JObject o)
                    {
                        continue;
                    }
                    var row = new Row
                    {
                        Stage = (string?)o["stage"] ?? "",
                        Invocation =
                            (string?)o["invocation"] ?? "",
                        ExitCode = o["exitCode"]?.Value<int>() ?? -1,
                        TimedOut =
                            o["timedOut"]?.Value<bool>() ?? false,
                        Verdict = (string?)o["verdict"] ?? "",
                        RunId = (string?)o["runId"],
                        Note = (string?)o["note"] ?? "",
                    };
                    if (o["ok"] is JToken ok)
                    {
                        row.Ok = ok.Value<bool>();
                    }
                    if (o["errorCodes"] is JArray codes)
                    {
                        row.ErrorCodes = codes
                            .Select(c => (string?)c ?? "?").ToArray();
                    }
                    restored.Rows.Add(row);
                }
                return restored;
            }
        }
    }
}
