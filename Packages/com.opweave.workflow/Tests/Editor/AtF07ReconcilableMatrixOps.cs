#nullable enable

// T-W4.6-04 [Edit] shared machinery for local:T-W4.6-04:atf07-reconcilable-20x6
// — the twenty standard Reconcilable Operations of SPEC §I driven through the
// six §F5 cases at the real Runner/recovery boundary (AT-F07). This file owns
// the per-Operation spec table (world prep, plan inputs, the case-specific
// disturbance and the world assertions each §F5 verdict prescribes) plus the
// [op -> hold] park, journal surgery, recovery pass and Git fixture helpers
// both the in-domain suite (cases 1-5, AtF07ReconcilableMatrixTests) and the
// real-Editor-restart child scenarios (case 6, InterruptionScenarioEntry's
// arrange-matrix / verify-matrix) share.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Recovery;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// The §F5 per-Operation world description the AT-F07 matrix drives: what
    /// the arrange phase builds, how each interruption case perturbs it, and
    /// what the recovered world must look like. Cases share the park /
    /// truncate / recover skeleton; only the world differs — exactly the
    /// injection the §F5 six-case table prescribes.
    /// </summary>
    internal enum MatrixVerdict
    {
        /// NotApplied → the resumed step re-executes once, parks at the hold.
        Reexec,

        /// Completed → the recorded evidence is adopted (reconciled:true).
        Adopted,

        /// Unknown → NeedsReview, no automatic success or re-execution.
        Review,
    }

    internal sealed class MatrixOp
    {
        internal string Key = "";
        internal string OpId = "";
        internal char Seed;
        internal Action Prep = () => { };
        internal Func<Dictionary<string, InputSource>> Inputs = () =>
            new Dictionary<string, InputSource>();
        internal IReadOnlyDictionary<string, string>? Outputs;
        internal Action Applied = () => { };
        internal MatrixVerdict C1 = MatrixVerdict.Review;
        internal Action? Unapply;
        internal Action? AfterC1;
        internal MatrixVerdict C2 = MatrixVerdict.Adopted;
        internal Action? AfterC2;
        internal Action? C3;
        internal Action? AfterC3;
        internal bool C4Refused;
        internal Action? C4Prep;
        internal Action? C4Unapply;
        internal MatrixVerdict C4 = MatrixVerdict.Review;
        internal Action? AfterC4;
        internal Action? C5;
        internal Action? AfterC5;
        // The package Operations' pre-state view override for a case whose
        // recorded snapshot must differ from the default pre-state.
        internal Func<PackageInstallView>? C4AddView;
        // A hook between accept and the parking tick — the
        // prefab.save_contents ownership binding runs there.
        internal Action<string>? Bind;
    }

    internal static class AtF07Matrix
    {
        internal static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        internal static string ProbeDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveAtf07Matrix");

        internal static string StoreRootFor(string key) =>
            Path.Combine(ProbeDir, "run-" + key);

        internal const string HoldOp = "test.atf07matrix.hold";
        internal const string WorkflowId = "example.atf07.matrix";
        internal const string Folder = "Assets/OpWeaveAtf07M";

        // The project-relative generated fixture trees a cloned child
        // project must never inherit: Folder — this matrix's own
        // residue — and "Assets/OpWeaveAtf07", the probe folder the
        // interruption scenarios generate (InterruptionScenarioEntry's
        // ProbeFolder). A raw File.Copy clone bakes either one into the
        // child project, and a generation-stamped clone carries its own
        // previous children's output — both leave the arrange
        // Operations' never-overwrite targets occupied (OW-UNITY-005).
        // Shared by every AT-F07 clone fixture so the exclusion and the
        // fail-closed scrub name the same set.
        internal static readonly string[] CloneExcludedFolders =
        {
            Folder,
            "Assets/OpWeaveAtf07",
        };

        internal const string PkgName = "com.opweave.fixture.atf07git";
        internal const string PkgTag = "vatf07";
        internal static readonly string[] OpKeys =
        {
            "scene.create", "go.create", "go.delete",
            "component.add", "component.remove",
            "prefab.create_from", "prefab.instantiate", "prefab.unpack",
            "prefab.create_variant", "prefab.open_contents",
            "prefab.save_contents",
            "asset.create_material", "asset.create_so",
            "asset.move", "asset.copy", "asset.delete",
            "script.template", "script.create",
            "package.add", "package.remove",
        };

        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        internal static string Disk(string assetPath) =>
            Path.Combine(
                ProjectRoot, assetPath.Replace('/', Path.DirectorySeparatorChar));

        internal static string P(string key, string file) => Folder + "/" + key + "/" + file;

        // ── Registration ────────────────────────────────────────────────

        // Every Operation of the matrix at its fingerprint seed, the package
        // Operations over the deterministic three-channel view seam, and the
        // hold Operation that parks each Run mid-flight — one registration
        // set shared by the in-domain suite and the restart child.
        internal static void RegisterAll(
            RunnerHostFixture fixture,
            Func<PackageInstallView> addView,
            Func<PackageInstallView> removeView)
        {
            Reg(fixture, new CreateSceneOperation(), 'a');
            Reg(fixture, new GameObjectCreateOperation(), 'c');
            Reg(fixture, new GameObjectDeleteOperation(), 'e');
            Reg(fixture, new ComponentAddOperation(), '0');
            Reg(fixture, new ComponentRemoveOperation(), '2');
            Reg(fixture, new PrefabCreateFromGameObjectOperation(), 'b');
            Reg(fixture, new PrefabInstantiateOperation(), 'd');
            Reg(fixture, new PrefabUnpackOperation(), 'f');
            Reg(fixture, new PrefabCreateVariantOperation(), 'h');
            Reg(fixture, new PrefabOpenContentsOperation(), 'j');
            Reg(fixture, new PrefabSaveContentsOperation(), 'k');
            Reg(fixture, new CreateMaterialOperation(), 'm');
            Reg(fixture, new CreateScriptableObjectOperation(), 'n');
            // The allowed-path seams the default ctors cannot reach in a
            // fixture: the default binding reads OpWeaveRunnerHost.Current
            // — null without Install — and fails closed, while the real
            // production binding resolves the executing Run's accepted
            // settings snapshot (SPEC §H4.1). The ?? fixture.AllowedPaths
            // fallback is the same one RunnerHostFixture and
            // SameSessionHost wire their requirement evaluator with: a
            // same-session recovery host drives steps for a Run the
            // arranging host still holds — and a never-started Run sits
            // Queued there, outside ActiveRunAllowedPaths's active window,
            // so the stale host reports null where the fixture's own
            // declared set (the very set the Run's accept validated) must
            // stand in. script.create's codePaths scope the write to the
            // matrix folder only.
            Reg(fixture, new MoveAssetOperation(
                    () => fixture.Host.ActiveRunAllowedPaths ??
                        fixture.AllowedPaths), 'p');
            Reg(fixture, new CopyAssetOperation(), 'q');
            Reg(fixture, new DeleteAssetOperation(
                    () => fixture.Host.ActiveRunAllowedPaths ??
                        fixture.AllowedPaths), 'r');
            Reg(fixture, new CreateScriptFromTemplateOperation(), 's');
            Reg(fixture, new CreateScriptOperation(
                    () => new[] { Folder + "/" }), 't');
            Reg(fixture, new UnityPackageAddOperation(
                    static () => Result<OpWeaveSettings>.Success(FixtureSettings()),
                    static id => PackageResolvedCondition.InitialToken(id, true),
                    new DoneCondition(),
                    addView),
                'u');
            Reg(fixture, new UnityPackageRemoveOperation(
                    static name => PackageResolvedCondition.InitialToken(name, false),
                    new DoneCondition(),
                    removeView),
                'v');
            Reg(fixture,
                new RunnerHostFixture.ControlledWaitableOperation(HoldOp), '4');
            // The type_exists requirements of component.add and
            // asset.create_so read the injected static-type probe — the
            // same Probe.Know seeding the AT-02 recovery fixtures use.
            fixture.Probe.Know("UnityEngine.BoxCollider");
            fixture.Probe.Know(typeof(ProbeFieldsAsset).FullName!);
        }

        // The 64-hex fingerprint pair a RegisteredOperation and its Plan
        // step must agree on byte-exactly (SPEC §D7 / PlanJsonCodec's
        // steps.descriptorHash and steps.implementationHash rules): the
        // seeded-character scheme of RunnerHostFixture.Step cannot sign the
        // non-hex seeds this table uses, so the matrix derives its pair
        // deterministically instead — the same value in the in-domain
        // fixture and in the arrange/verify children across the real
        // process boundary of case 6.
        internal static string Fingerprint(char seed, int slot) =>
            CanonicalJson.Sha256(new JValue("atf07-matrix:" + slot + ":" + seed));

        private static void Reg(RunnerHostFixture fixture, IOperation op, char seed) =>
            fixture.Operations.Add(new RegisteredOperation(
                op.Descriptor,
                OperationOrigin.Standard,
                "Example.Operations",
                null,
                Fingerprint(seed, 0),
                Fingerprint(seed, 1))
            {
                Implementation = op,
            });

        internal static OpWeaveSettings FixtureSettings()
        {
            var parsed = OpWeaveSettingsLoader.Parse(
                "{\"version\":2,\"allowedPackageSources\":[" +
                "\"registry:com.unity.*\"," +
                "\"git:" + GitOrigin + "\"]}");
            Assert.IsTrue(parsed.Ok, "fixture settings must parse");
            return parsed.Value!;
        }

        private sealed class DoneCondition : IWaitCondition
        {
            public WaitStatus Check(JsonValue token) => WaitStatus.Done();
        }

        // ── The local Git fixture repository ────────────────────────────

        // A real local repository the test creates, commits to and tags —
        // the Git URL form per T-W2.12-05, no external remote. The dep URL
        // is the admissible file:// origin; the tag the matrix exercises is
        // created (and for the changed-commit case, moved) locally.
        internal static string FixtureRoot => Path.Combine(ProbeDir, "gitrepo");
        internal static string BareRepo => Path.Combine(FixtureRoot, "bare.git");

        // The admissible SG-19 Git URL form per T-W2.12-05 — the same
        // fixture.opweave.invalid shape the Git reload tests use. The
        // deterministic package-state seam never fetches the dep, so no
        // url.<local>.insteadOf rewrite is armed; the local bare
        // repository the test builds supplies every commit SHA the
        // evidence channels report, with tags created and moved locally
        // and no external remote.
        internal const string GitOrigin =
            "https://fixture.opweave.invalid/atf07/repo.git";
        internal static string GitDep(string revision) =>
            GitOrigin + "?path=/pkgs/pkg#" + revision;

        internal sealed class GitResult
        {
            internal int Exit;
            internal string StdOut = "";
            internal string StdErr = "";
            internal string FirstLine => (StdOut + StdErr)
                .Split('\n').FirstOrDefault(l => l.Length > 0)?.Trim() ?? "";
        }

        internal static GitResult Git(string args, string? workDir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = args,
                WorkingDirectory = workDir ?? ProjectRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var result = new GitResult();
            using (var p = Process.Start(psi)!)
            {
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(60000))
                {
                    try { p.Kill(); } catch { /* best effort */ }
                    Assert.Fail("git timed out: " + args);
                }
                result.Exit = p.ExitCode;
                result.StdOut = so.Result;
                result.StdErr = se.Result;
            }
            return result;
        }

        internal static void AssertGit(GitResult r, string what) =>
            Assert.That(r.Exit, Is.EqualTo(0),
                $"git {what} failed (exit {r.Exit}): {r.FirstLine}");

        // Builds the fixture repository: a package directory under pkgs/pkg,
        // two commits, and the vatf07 tag pinned to the first — returns the
        // tagged commit and HEAD so the matrix can pin and later move the
        // tag. Idempotent across repeated calls on an existing fixture.
        internal static (string taggedSha, string headSha) EnsureGitFixture()
        {
            var src = Path.Combine(FixtureRoot, "src");
            if (!Directory.Exists(BareRepo))
            {
                Directory.CreateDirectory(Path.Combine(src, "pkgs", "pkg"));
                File.WriteAllText(
                    Path.Combine(src, "pkgs", "pkg", "package.json"),
                    "{\n  \"name\": \"" + PkgName + "\",\n" +
                    "  \"version\": \"1.0.0\",\n  \"unity\": \"6000.0\"\n}\n");
                AssertGit(Git("init", src), "init");
                AssertGit(Git("config user.email atf07@fixture", src), "user.email");
                AssertGit(Git("config user.name atf07", src), "user.name");
                AssertGit(Git("add .", src), "add");
                AssertGit(Git("commit -m c1", src), "commit c1");
                File.WriteAllText(
                    Path.Combine(src, "pkgs", "pkg", "second.txt"), "two\n");
                AssertGit(Git("add .", src), "add 2");
                AssertGit(Git("commit -m c2", src), "commit c2");
                var tagged = Git("rev-parse HEAD~1", src).StdOut.Trim();
                AssertGit(Git("tag -f " + PkgTag + " " + tagged, src), "tag");
                AssertGit(
                    Git("clone --bare " + src + " " + BareRepo, FixtureRoot),
                    "bare clone");
            }
            // MoveTagToHead permanently moves the shared tag — re-pin it to
            // the first commit on every call, whether the bare repository
            // was just built or already existed, so the dep's tagged
            // revision is deterministic per case and per run.
            var first = Git("rev-parse HEAD~1", BareRepo);
            AssertGit(first, "rev-parse HEAD~1");
            AssertGit(
                Git("tag -f " + PkgTag + " " + first.StdOut.Trim(), BareRepo),
                "re-pin tag");
            var t = Git("rev-parse --verify refs/tags/" + PkgTag, BareRepo);
            AssertGit(t, "rev-parse tag");
            var h = Git("rev-parse HEAD", BareRepo);
            AssertGit(h, "rev-parse HEAD");
            return (t.StdOut.Trim(), h.StdOut.Trim());
        }

        // Moves the local tag to a different commit and returns the new sha —
        // the "artifact changed by another operation" package injection.
        internal static string MoveTagToHead()
        {
            var head = Git("rev-parse HEAD", BareRepo);
            AssertGit(head, "rev-parse HEAD");
            var sha = head.StdOut.Trim();
            AssertGit(Git("tag -f " + PkgTag + " " + sha, BareRepo), "tag -f");
            return sha;
        }

        // ── PackageInstallView builders (the three-channel seam) ────────

        internal static PackageInstallView AbsentView() =>
            new PackageInstallView(
                new JObject(), new JObject(), Array.Empty<ResolvedPackageView>());

        internal static PackageInstallView GitInstalledView(
            string dep, string commit, string requested) =>
            new PackageInstallView(
                new JObject { [PkgName] = dep },
                new JObject
                {
                    [PkgName] = new JObject
                    {
                        ["version"] = dep,
                        ["source"] = "git",
                        ["hash"] = commit,
                    },
                },
                new[]
                {
                    new ResolvedPackageView(
                        PkgName, "1.0.0", "git", dep, commit, requested),
                });

        // Manifest entry landed, lockfile and registry silent — the partial
        // side effect of case 3.
        internal static PackageInstallView PartialAddView(string dep) =>
            new PackageInstallView(
                new JObject { [PkgName] = dep },
                new JObject(), Array.Empty<ResolvedPackageView>());

        // Manifest and lockfile cleared, the registered list still carries
        // the package — the partial remove of case 3.
        internal static PackageInstallView PartialRemoveView(
            string dep, string commit, string requested) =>
            new PackageInstallView(
                new JObject(), new JObject(),
                new[]
                {
                    new ResolvedPackageView(
                        PkgName, "1.0.0", "git", dep, commit, requested),
                });

        // A same-name package whose provenance is not the recorded Git
        // install — a registry artifact standing where the remove's
        // evidence row points (case 4 for package.remove).
        internal static PackageInstallView RegistryInstalledView() =>
            new PackageInstallView(
                new JObject { [PkgName] = "9.9.9" },
                new JObject
                {
                    [PkgName] = new JObject
                    {
                        ["version"] = "9.9.9",
                        ["source"] = "registry",
                    },
                },
                new[]
                {
                    new ResolvedPackageView(
                        PkgName, "9.9.9", "registry", "9.9.9", null, null),
                });

        // ── Park / truncate / recover ───────────────────────────────────

        internal static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            IReadOnlyDictionary<string, InputSource>? inputs = null,
            IReadOnlyDictionary<string, string>? outputTypes = null,
            int next = -1, Idempotency idempotency = Idempotency.Unsafe) =>
            new PlanStep(
                index,
                nodeId,
                operationId,
                1,
                Fingerprint(hashSeed, 0),
                Fingerprint(hashSeed, 1),
                inputs ?? new Dictionary<string, InputSource>(),
                outputTypes ?? new Dictionary<string, string>(),
                new Dictionary<string, int> { ["next"] = next },
                Array.Empty<string>(),
                30,
                new RetryPolicy(),
                idempotency);

        internal static WorkflowDocument Doc(
            IReadOnlyList<(string id, string operation)> nodes,
            params (string from, string to)[] edges) =>
            RunnerHostFixture.Doc(
                WorkflowId,
                nodes.Select(n => new NodeData
                    { Id = n.id, Operation = n.operation, Version = 1 }).ToList(),
                edges.Select(e => new ControlEdge(e.from, e.to)).ToList());

        internal static string Accept(
            RunnerHostFixture fixture, CompiledPlan plan, WorkflowDocument doc)
        {
            var accepted = fixture.Host.AcceptRun(
                plan, doc, ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok,
                "accept failed: " + Describe(accepted.Diagnostics));
            return accepted.Value!.RunId;
        }

        internal static void Tick(RunnerHostFixture fixture)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            var tick = fixture.Host.Tick();
            Assert.IsTrue(tick.Ok, "tick failed: " + Describe(tick.Diagnostics));
        }

        internal static RunRecoveryReport Recover(RunnerHostFixture fixture)
        {
            var recovered = fixture.Host.RecoverRuns();
            Assert.IsTrue(recovered.Ok,
                "recovery failed: " + Describe(recovered.Diagnostics));
            Assert.IsNotNull(recovered.Value);
            return recovered.Value!;
        }

        // Ticks the recovered Run to its decided state: a NeedsReview Run
        // stops immediately (no resume was journaled), a resumed Run
        // settles when the hold's step_waiting{step:1} is the journal's
        // last durable record — the re-executed or adopted step 0 has then
        // run its full course and the Run is parked mid-flight again.
        internal static void Settle(RunnerHostFixture fixture, string runId)
        {
            var journal = RunnerHostFixture.JournalPath(fixture.Root, runId);
            for (var i = 0; i < 40; i++)
            {
                var state = fixture.Host.Coordinator.StateOf(runId);
                if (state == RunState.NeedsReview)
                {
                    return;
                }
                var lines = File.Exists(journal)
                    ? File.ReadAllLines(journal)
                    : Array.Empty<string>();
                if (lines.Length != 0 &&
                    lines[lines.Length - 1].Contains("\"type\":\"step_waiting\"") &&
                    lines[lines.Length - 1].Contains("\"step\":1"))
                {
                    var flushed = fixture.Host.FlushJournal();
                    Assert.IsTrue(flushed.Ok,
                        "journal flush failed: " + Describe(flushed.Diagnostics));
                    return;
                }
                // A re-attached never-started Run sits at its Queued
                // position — SPEC §F4 adopts a Queued Run without
                // resuming it, so the first Tick's start gate dequeues
                // it; Queued is a legitimate transient here.
                Assert.IsTrue(
                    state is RunState.Running or RunState.Queued,
                    "the resumed Run left Running without parking or " +
                    "NeedsReview (was " + state + "); journal: " +
                    string.Join(" | ", lines));
                Tick(fixture);
            }
            Assert.Fail("the resumed Run never settled; journal: " +
                string.Join(" | ", Lines(fixture.Root, runId)));
        }

        // The host-driven form of Settle for the T-W4.6-14 same-session
        // host (the domain-reload boundary rebuilds the host, not the
        // fixture). waitStep selects the step_waiting index that counts as
        // parked: 1 for the hold, 0 for an Operation's own wait; -1
        // accepts either — a waitable re-parks at its own wait, an
        // immediate Operation continues to the hold's. The clock-owning
        // fixture comes along because a Waiting step's next poll is due
        // PollIntervalMs after the last tick — the fake clock must advance
        // before each tick exactly as Tick(fixture) does, or a gated wait
        // never fires and the Run never settles.
        internal static void Settle(
            OpWeaveRunnerHost host, RunnerHostFixture fixture,
            string root, string runId, int waitStep = 1)
        {
            var journal = RunnerHostFixture.JournalPath(root, runId);
            for (var i = 0; i < 40; i++)
            {
                var state = host.Coordinator.StateOf(runId);
                if (state == RunState.NeedsReview)
                {
                    return;
                }
                var lines = File.Exists(journal)
                    ? File.ReadAllLines(journal)
                    : Array.Empty<string>();
                if (lines.Length != 0 &&
                    lines[lines.Length - 1].Contains("\"type\":\"step_waiting\"") &&
                    (waitStep < 0 || lines[lines.Length - 1].Contains(
                        "\"step\":" + waitStep)))
                {
                    var flushed = host.FlushJournal();
                    Assert.IsTrue(flushed.Ok,
                        "journal flush failed: " + Describe(flushed.Diagnostics));
                    return;
                }
                // A re-attached never-started Run sits at its Queued
                // position — SPEC §F4 adopts a Queued Run without
                // resuming it, so the first Tick's start gate dequeues
                // it; Queued is a legitimate transient here.
                Assert.IsTrue(
                    state is RunState.Running or RunState.Queued,
                    "the resumed Run left Running without parking or " +
                    "NeedsReview (was " + state + "); journal: " +
                    string.Join(" | ", lines));
                fixture.Clock.Advance(TimeSpan.FromSeconds(1));
                var tick = host.Tick();
                Assert.IsTrue(tick.Ok,
                    "tick failed: " + Describe(tick.Diagnostics));
            }
            Assert.Fail("the resumed Run never settled; journal: " +
                string.Join(" | ", Lines(root, runId)));
        }

        // The host-driven form of the recovery pass for the same-session
        // host — identical checks to Recover(fixture).
        internal static RunRecoveryReport Recover(
            OpWeaveRunnerHost host)
        {
            var recovered = host.RecoverRuns();
            Assert.IsTrue(recovered.Ok,
                "recovery failed: " + Describe(recovered.Diagnostics));
            Assert.IsNotNull(recovered.Value);
            Assert.IsTrue(recovered.Value!.ExclusionHeld,
                "the recovery pass holds the exclusion");
            return recovered.Value!;
        }

        // Host-driven verdict assertions for the same-session rows — the
        // same journal facts AssertReexecuted/AssertAdopted/
        // AssertNeedsReview check, read off a host rather than a fixture.
        internal static void AssertReexecuted(
            string root, OpWeaveRunnerHost host, string runId, string because)
        {
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId, "\"type\":\"run_resumed\""),
                because + ": the NotApplied verdict resumes the Run; journal: " +
                string.Join(" | ", Lines(root, runId)));
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_succeeded\"", "\"step\":0"),
                because + ": the re-executed step reaches step_succeeded{0}");
            Assert.AreEqual(
                RunState.Running, host.Coordinator.StateOf(runId),
                because + ": the re-executed Run must re-park at the hold");
        }

        internal static void AssertAdopted(
            string root, OpWeaveRunnerHost host, string runId, string because)
        {
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_succeeded\"", "\"step\":0",
                    "\"reconciled\":true"),
                because + ": the held evidence row is adopted step_succeeded " +
                "reconciled:true; journal: " + string.Join(" | ", Lines(root, runId)));
            Assert.AreEqual(
                RunState.Running, host.Coordinator.StateOf(runId),
                because + ": the adopted Run must continue to the parked hold");
        }

        internal static void AssertNeedsReview(
            string root, OpWeaveRunnerHost host, string runId, string because)
        {
            Assert.AreEqual(
                RunState.NeedsReview, host.Coordinator.StateOf(runId),
                because + " must end NeedsReview; journal: " +
                string.Join(" | ", Lines(root, runId)));
            Assert.IsFalse(
                RunnerHostFixture.JournalHas(root, runId, "\"type\":\"run_resumed\""),
                because + ": a review-needed resume never journals run_resumed");
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_needs_review\"", "\"step\":0"),
                because + ": the Unknown verdict is journaled step_needs_review");
        }

        // Accepts [step -> hold] and ticks: step 0 executes and the Run
        // parks mid-flight — at the hold's step_waiting{step:1}, or at the
        // Operation's own step_waiting{step:0} for waitable package steps.
        // idempotency is the PlanStep's declared policy — Reconcilable for
        // the §F5 matrix, Idempotent for the T-W4.6-14 generic rows.
        internal static string Park(
            RunnerHostFixture fixture, MatrixOp op,
            Idempotency idempotency = Idempotency.Reconcilable)
        {
            var steps = new[]
            {
                Step(0, "s", op.OpId, op.Seed, next: 1,
                    idempotency: idempotency,
                    inputs: op.Inputs(), outputTypes: op.Outputs),
                Step(1, "h", HoldOp, '4', next: -1,
                    idempotency: Idempotency.Idempotent),
            };
            var plan = RunnerHostFixture.Plan(WorkflowId, steps);
            var doc = Doc(new[] { ("s", op.OpId), ("h", HoldOp) }, ("s", "h"));
            var runId = Accept(fixture, plan, doc);
            op.Bind?.Invoke(runId);
            var journal = RunnerHostFixture.JournalPath(fixture.Root, runId);
            for (var i = 0; i < 40; i++)
            {
                Tick(fixture);
                var lines = File.Exists(journal)
                    ? File.ReadAllLines(journal)
                    : Array.Empty<string>();
                if (lines.Length != 0 &&
                    lines[lines.Length - 1].Contains("\"type\":\"step_waiting\""))
                {
                    var flushed = fixture.Host.FlushJournal();
                    Assert.IsTrue(flushed.Ok,
                        "journal flush failed: " + Describe(flushed.Diagnostics));
                    Assert.AreEqual(
                        RunState.Running, fixture.Host.Coordinator.StateOf(runId),
                        op.OpId + " did not park mid-flight; journal: " +
                        string.Join(" | ", RunnerHostFixture.JournalLines(
                            fixture.Root, runId)));
                    return runId;
                }
                Assert.AreEqual(
                    RunState.Running, fixture.Host.Coordinator.StateOf(runId),
                    op.OpId + " left Running without parking; journal: " +
                    string.Join(" | ", RunnerHostFixture.JournalLines(
                        fixture.Root, runId)));
            }
            Assert.Fail(op.OpId + " never reached step_waiting; journal: " +
                string.Join(" | ", RunnerHostFixture.JournalLines(
                    fixture.Root, runId)));
            return runId;
        }

        internal static string[] Lines(string root, string runId) =>
            RunnerHostFixture.JournalLines(root, runId);

        internal static void TruncateStarted(string root, string runId)
        {
            var lines = Lines(root, runId);
            var cut = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("\"type\":\"step_started\"") &&
                    lines[i].Contains("\"step\":0"))
                {
                    cut = i;
                    break;
                }
            }
            Assert.GreaterOrEqual(cut, 0,
                "the journal never recorded step_started{0}: " +
                string.Join(" | ", lines));
            File.WriteAllText(
                RunnerHostFixture.JournalPath(root, runId),
                string.Join("\n", lines.Take(cut + 1)) + "\n", Utf8);
        }

        internal static void AssertNeedsReview(
            string root, RunnerHostFixture fixture, string runId, string because)
        {
            Assert.AreEqual(
                RunState.NeedsReview, fixture.Host.Coordinator.StateOf(runId),
                because + " must end NeedsReview; journal: " +
                string.Join(" | ", Lines(root, runId)));
            Assert.IsFalse(
                RunnerHostFixture.JournalHas(root, runId, "\"type\":\"run_resumed\""),
                because + ": a review-needed resume never journals run_resumed");
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_needs_review\"", "\"step\":0"),
                because + ": the Unknown verdict is journaled step_needs_review");
        }

        // The adopted (Completed) resume: the recorded evidence row held,
        // so the recovery pass journals the reconciled success and the Run
        // continues to the parked hold — never a second Execute.
        internal static void AssertAdopted(
            string root, RunnerHostFixture fixture, string runId, string because)
        {
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_succeeded\"", "\"step\":0",
                    "\"reconciled\":true"),
                because + ": the held evidence row is adopted step_succeeded " +
                "reconciled:true; journal: " + string.Join(" | ", Lines(root, runId)));
            Assert.AreEqual(
                RunState.Running, fixture.Host.Coordinator.StateOf(runId),
                because + ": the adopted Run must continue to the parked hold");
        }

        // The re-executed (NotApplied) resume: run_resumed, the step runs
        // again and reaches step_succeeded{step:0} without a reconciled
        // adoption, and the Run parks at the hold again.
        internal static void AssertReexecuted(
            string root, RunnerHostFixture fixture, string runId, string because)
        {
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId, "\"type\":\"run_resumed\""),
                because + ": the NotApplied verdict resumes the Run; journal: " +
                string.Join(" | ", Lines(root, runId)));
            Assert.IsTrue(
                RunnerHostFixture.JournalHasAll(
                    root, runId, "\"type\":\"step_succeeded\"", "\"step\":0"),
                because + ": the re-executed step reaches step_succeeded{0}");
            Assert.AreEqual(
                RunState.Running, fixture.Host.Coordinator.StateOf(runId),
                because + ": the re-executed Run must re-park at the hold");
        }

        internal static string Describe(IReadOnlyList<Diagnostic> diagnostics)
        {
            if (diagnostics.Count == 0)
            {
                return "<no diagnostics>";
            }
            return string.Join("; ",
                diagnostics.Select(d => d.Code + " " + d.Message));
        }

        // ── World helpers ───────────────────────────────────────────────

        internal static void EnsureFolder(string folder)
        {
            if (!AssetDatabase.IsValidFolder(folder))
            {
                var parent = Path.GetDirectoryName(folder)!.Replace('\\', '/');
                EnsureFolder(parent);
                AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
            }
        }

        internal static void WriteAssetFile(string assetPath, string content)
        {
            EnsureFolder(Path.GetDirectoryName(assetPath)!.Replace('\\', '/'));
            File.WriteAllText(Disk(assetPath), content);
            AssetDatabase.ImportAsset(assetPath);
        }

        internal static string CreateTextAsset(string assetPath, string content)
        {
            WriteAssetFile(assetPath, content);
            var guid = AssetDatabase.AssetPathToGUID(assetPath);
            Assert.That(guid, Is.Not.Empty, "no guid for " + assetPath);
            return guid;
        }

        internal static string CreatePrefab(string assetPath, string objectName)
        {
            var go = new GameObject(objectName);
            try
            {
                EnsureFolder(Path.GetDirectoryName(assetPath)!.Replace('\\', '/'));
                var prefab = PrefabUtility.SaveAsPrefabAsset(go, assetPath);
                Assert.IsNotNull(prefab, "SaveAsPrefabAsset failed for " + assetPath);
                return AssetDatabase.AssetPathToGUID(assetPath);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        internal static void ForeignFile(string assetPath, string content)
        {
            File.WriteAllText(Disk(assetPath), content);
            AssetDatabase.Refresh();
        }

        // A torn write: the payload file exists but only half of it ever
        // landed — the §F5 partial side effect a content-identity evidence
        // row can never adopt. (Dropping the .meta alone never perturbs
        // the evidence: the artifact hash strips its guid line, so a
        // re-imported guid-renewed file hashes identically, and the
        // recorded guid may keep resolving to the live path.)
        internal static void TornWrite(string assetPath)
        {
            var disk = Disk(assetPath);
            var full = File.ReadAllText(disk);
            File.WriteAllText(disk, full.Substring(0, full.Length / 2));
            AssetDatabase.Refresh();
        }

        internal static GameObject FindByName(string name) =>
            UnityEngine.Object.FindObjectsByType<Transform>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Select(t => t.gameObject)
                .FirstOrDefault(g => g.name == name)!;

        internal static int CountByName(string name) =>
            UnityEngine.Object.FindObjectsByType<Transform>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Count(t => t.gameObject.name == name);

        internal const string BaseScenePath = Folder + "/Base.unity";

        // A saved, empty base scene is the deterministic pre-state every
        // matrix case runs from: a batchmode Editor opens on an unsaved
        // untitled scene whose presence makes unity.scene.create's additive
        // mode fail outright (OW-UNITY-011) and whose empty path no
        // scene-keyed evidence row can re-prove. NewScene(Single) also
        // closes whatever the previous case left loaded, so no foreign
        // scene leaks into a snapshot.
        internal static Scene EnsureBaseScene()
        {
            EnsureFolder(Folder);
            var scene = EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.IsTrue(
                EditorSceneManager.SaveScene(scene, BaseScenePath),
                "the matrix base scene must save");
            return scene;
        }

        // ── The case-6 restart arrange: per-Operation world prep and the
        // [op -> hold] park the arrange-matrix child runs for every key.
        // The child calls this on its own store root; the dep is the local
        // Git fixture URL the parent built (tags created and moved locally,
        // no external remote).

        // The SPEC §F5 case-6 verdict per Operation: file-identity and
        // persisted package evidence survive a real process boundary and
        // are adopted; session-bound Unity handles can never be re-proven
        // in a new Editor session (SPEC §F5 common rule 3) and end
        // NeedsReview; open_contents' dead session is provably absent and
        // re-executes once.
        internal static MatrixVerdict RestartVerdict(string key) =>
            key switch
            {
                "prefab.open_contents" => MatrixVerdict.Reexec,
                "scene.create" or "go.create" or "go.delete" or
                "component.add" or "component.remove" or
                "prefab.instantiate" or "prefab.unpack" => MatrixVerdict.Review,
                _ => MatrixVerdict.Adopted,
            };

        // The per-key plan inputs of the restart arrange — identical to the
        // in-domain spec table (the child's session can build every Ref a
        // parked plan needs). baseFolder scopes the key's input and product
        // paths: the arrange-fault child parks several Runs of the same key
        // — one per fault cell — inside one Editor session, and a
        // never-overwrite product left at a shared Folder/key path makes
        // the next cell's create target occupied (OW-UNITY-005), so each
        // fault entry arranges under its own Folder/<key--fault>.
        private static Constant Cst(string json) =>
            new Constant(RunnerHostFixture.Json(json));

        // The C# type name a script-producing cell writes: the folder's
        // last segment IS the cell identity (Folder/<key> for the §F5
        // matrix, Folder/<key>--<fault> for a fault cell), and every
        // cell of the same script Operation shares one Editor project's
        // global namespace — two cells emitting the same class name
        // leave the project uncompilable (CS0101), and the next child
        // Editor then aborts at startup before writing its verdicts.
        // Folding the cell segment into the name keeps each cell's type
        // unique; script.template's file name is the class name itself.
        private static string CellTypeName(string prefix, string folder)
        {
            var segment = folder.Substring(folder.LastIndexOf('/') + 1);
            var name = new StringBuilder(prefix);
            foreach (var part in segment.Split('.', '-'))
            {
                if (part.Length == 0)
                {
                    continue;
                }
                name.Append(char.ToUpperInvariant(part[0]));
                name.Append(part.Substring(1));
            }
            return name.ToString();
        }

        internal static (PlanStep[] steps, Action<string>? bind) ArrangeSteps(
            string key, string dep, string? baseFolder = null)
        {
            var folder = baseFolder ?? Folder + "/" + key;
            switch (key)
            {
                case "scene.create":
                    EnsureFolder(folder);
                    return (new[]
                    {
                        Step(0, "s", CreateSceneOperation.OperationId, 'a', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["path"] = Cst("\"" + folder + "/Created.unity\""),
                                ["setup"] = Cst("\"empty\""),
                                ["mode"] = Cst("\"additive\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["scene"] = "unity.SceneRef" }),
                    }, null);
                case "go.create":
                    return (new[]
                    {
                        Step(0, "s", GameObjectCreateOperation.OperationId, 'c', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                                { ["name"] = Cst("\"Atf07MGoCreate\"") },
                            outputTypes: new Dictionary<string, string>
                                { ["gameObject"] = "unity.GameObjectRef" }),
                    }, null);
                case "go.delete":
                {
                    var target = new GameObject("Atf07MGoDelete");
                    return (new[]
                    {
                        Step(0, "s", GameObjectDeleteOperation.OperationId, 'e', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["target"] = new Constant(new RefResolver().ToRef(
                                    target, "unity.GameObjectRef")),
                            }),
                    }, null);
                }
                case "component.add":
                    new GameObject("Atf07MCompAdd");
                    return (new[]
                    {
                        Step(0, "s", ComponentAddOperation.OperationId, '0', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["target"] = Cst(
                                    "{\"kind\":\"gameObject\",\"path\":\"/Atf07MCompAdd\"}"),
                                ["componentType"] = Cst("\"UnityEngine.BoxCollider\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["component"] = "unity.ComponentRef<unity.Component>" }),
                    }, null);
                case "component.remove":
                {
                    var go = new GameObject("Atf07MCompRemove");
                    go.AddComponent<BoxCollider>();
                    var comp = go.AddComponent<BoxCollider>();
                    return (new[]
                    {
                        Step(0, "s", ComponentRemoveOperation.OperationId, '2', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["component"] = new Constant(new RefResolver().ToRef(
                                    comp, "unity.ComponentRef<unity.Component>")),
                            }),
                    }, null);
                }
                case "prefab.create_from":
                    EnsureFolder(folder);
                    new GameObject("Atf07MSource");
                    return (new[]
                    {
                        Step(0, "s",
                            PrefabCreateFromGameObjectOperation.OperationId, 'b', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["source"] = Cst(
                                    "{\"kind\":\"gameObject\",\"path\":\"/Atf07MSource\"}"),
                                ["path"] = Cst("\"" + folder + "/FromGo.prefab\""),
                                ["connect"] = Cst("false"),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["prefab"] = "unity.PrefabAssetRef" }),
                    }, null);
                case "prefab.instantiate":
                {
                    var p = folder + "/Atf07MBase.prefab";
                    var g = CreatePrefab(p, "Atf07MBase");
                    return (new[]
                    {
                        Step(0, "s", PrefabInstantiateOperation.OperationId, 'd', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["prefab"] = new Constant(
                                    PrefabContentsFixture.PrefabRef(g, p)),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["instance"] = "unity.PrefabInstanceRef" }),
                    }, null);
                }
                case "prefab.unpack":
                {
                    var p = folder + "/Atf07MUnpack.prefab";
                    CreatePrefab(p, "Atf07MUnpack");
                    var inst = (GameObject)PrefabUtility.InstantiatePrefab(
                        AssetDatabase.LoadAssetAtPath<GameObject>(p));
                    return (new[]
                    {
                        Step(0, "s", PrefabUnpackOperation.OperationId, 'f', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["instance"] = new Constant(new RefResolver().ToRef(
                                    inst, "unity.PrefabInstanceRef")),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["gameObject"] = "unity.GameObjectRef" }),
                    }, null);
                }
                case "prefab.create_variant":
                {
                    var b = folder + "/VariantBase.prefab";
                    var g = CreatePrefab(b, "Atf07MVBase");
                    return (new[]
                    {
                        Step(0, "s", PrefabCreateVariantOperation.OperationId, 'h', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["base"] = new Constant(
                                    PrefabContentsFixture.PrefabRef(g, b)),
                                ["path"] = Cst("\"" + folder + "/Variant.prefab\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["variant"] = "unity.PrefabAssetRef" }),
                    }, null);
                }
                case "prefab.open_contents":
                {
                    var p = folder + "/OpenMe.prefab";
                    var g = CreatePrefab(p, "Atf07MOpen");
                    return (new[]
                    {
                        Step(0, "s", "unity.prefab.open_contents", 'j', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["prefab"] = new Constant(
                                    PrefabContentsFixture.PrefabRef(g, p)),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["root"] = "unity.GameObjectRef" }),
                    }, null);
                }
                case "prefab.save_contents":
                {
                    var p = folder + "/SaveMe.prefab";
                    var g = CreatePrefab(p, "Atf07MSave");
                    var contents = PrefabUtility.LoadPrefabContents(p);
                    var edit = new GameObject("Atf07MEdit");
                    edit.transform.SetParent(contents.transform, false);
                    return (new[]
                    {
                        Step(0, "s", "unity.prefab.save_contents", 'k', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["root"] = new Constant(new RefResolver(
                                        PrefabContentsResources.FindEditingRoot)
                                    .ToRef(contents, "unity.GameObjectRef")),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["prefab"] = "unity.PrefabAssetRef" }),
                    },
                    runId => PrefabContentsOwnership.Bind(
                        RunResourceScope.Of(runId, 0), g, contents));
                }
                case "asset.create_material":
                    WriteAssetFile(folder + "/Probe.shader",
                        "Shader \"OpWeave/Atf07Probe\"\n{\n" +
                        "    Properties { _Color (\"Color\", Color) = (1,1,1,1) }\n" +
                        "    SubShader { Pass { } }\n}\n");
                    return (new[]
                    {
                        Step(0, "s", CreateMaterialOperation.OperationId, 'm', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["path"] = Cst("\"" + folder + "/Mat.mat\""),
                                ["shader"] = Cst("\"OpWeave/Atf07Probe\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["material"] = "unity.AssetRef<unity.Material>" }),
                    }, null);
                case "asset.create_so":
                    EnsureFolder(folder);
                    return (new[]
                    {
                        Step(0, "s", CreateScriptableObjectOperation.OperationId, 'n',
                            next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["path"] = Cst("\"" + folder + "/Obj.asset\""),
                                ["type"] = Cst("\"" +
                                    typeof(ProbeFieldsAsset).FullName! + "\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["asset"] = "unity.AssetRef<unity.ScriptableObject>" }),
                    }, null);
                case "asset.move":
                {
                    var src = folder + "/Src.txt";
                    var g = CreateTextAsset(src, "atf07 move\n");
                    return (new[]
                    {
                        Step(0, "s", MoveAssetOperation.OperationId, 'p', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["asset"] = Cst("{\"kind\":\"asset\",\"guid\":\"" + g +
                                    "\",\"path\":\"" + src + "\"}"),
                                ["destination"] = Cst("\"" + folder + "/Dst.txt\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["asset"] = "unity.AssetRef<unity.Object>" }),
                    }, null);
                }
                case "asset.copy":
                {
                    var src = folder + "/CopySrc.txt";
                    var g = CreateTextAsset(src, "atf07 copy\n");
                    return (new[]
                    {
                        Step(0, "s", CopyAssetOperation.OperationId, 'q', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["asset"] = Cst("{\"kind\":\"asset\",\"guid\":\"" + g +
                                    "\",\"path\":\"" + src + "\"}"),
                                ["destination"] = Cst("\"" + folder + "/CopyDst.txt\""),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["asset"] = "unity.AssetRef<unity.Object>" }),
                    }, null);
                }
                case "asset.delete":
                {
                    var p = folder + "/Del.txt";
                    var g = CreateTextAsset(p, "atf07 delete\n");
                    CreateTextAsset(folder + "/DelSibling.txt", "sibling\n");
                    return (new[]
                    {
                        Step(0, "s", DeleteAssetOperation.OperationId, 'r', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["asset"] = Cst("{\"kind\":\"asset\",\"guid\":\"" + g +
                                    "\",\"path\":\"" + p + "\"}"),
                            }),
                    }, null);
                }
                case "script.template":
                {
                    // The template's file name is the class name — the
                    // per-cell type CellTypeName derives (see above), so
                    // coexisting cells never define one class twice.
                    var cls = CellTypeName("Atf07MTemplate", folder);
                    EnsureFolder(folder);
                    return (new[]
                    {
                        Step(0, "s", CreateScriptFromTemplateOperation.OperationId, 's',
                            next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["template"] = Cst("\"mono_behaviour\""),
                                ["className"] = Cst("\"" + cls + "\""),
                                ["folder"] = Cst("\"" + folder + "\""),
                            },
                            outputTypes: new Dictionary<string, string>
                            {
                                ["script"] = "unity.AssetRef<unity.MonoScript>",
                                ["typeName"] = "unity.TypeName",
                            }),
                    }, null);
                }
                case "script.create":
                {
                    // File name and class name are the same per-cell
                    // type — script.template's note above.
                    var cls = CellTypeName("Atf07MCreated", folder);
                    EnsureFolder(folder);
                    return (new[]
                    {
                        Step(0, "s", CreateScriptOperation.OperationId, 't', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["path"] = Cst("\"" + folder + "/" + cls + ".cs\""),
                                ["content"] = new Constant(JsonValue.From(
                                    new JValue("public sealed class " + cls + " {}\n"))),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["script"] = "unity.AssetRef<unity.MonoScript>" }),
                    }, null);
                }
                case "package.add":
                    return (new[]
                    {
                        Step(0, "s", UnityPackageAddOperation.OperationId, 'u', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["id"] = new Constant(JsonValue.From(new JValue(dep))),
                            },
                            outputTypes: new Dictionary<string, string>
                                { ["package"] = "core.Json" }),
                    }, null);
                case "package.remove":
                    return (new[]
                    {
                        Step(0, "s", UnityPackageRemoveOperation.OperationId, 'v', next: 1,
                            idempotency: Idempotency.Reconcilable,
                            inputs: new Dictionary<string, InputSource>
                            {
                                ["name"] = Cst("\"" + PkgName + "\""),
                            }),
                    }, null);
            }
            throw new ArgumentOutOfRangeException(nameof(key), key);
        }

        // ── T-W4.6-14: the Idempotent/Waitable mutation set ────────────
        //
        // The generic interruption matrix's second half: the eleven
        // Idempotent mutation Operations (SPEC §I) the §F5 six-case table
        // does not reach — every one re-executes on a bare step_started
        // tail (Idempotent is the author's re-execution contract, so no
        // Reconcile ever runs) and every resume is a poll continuation —
        // never a duplicate artifact, never a false Completed.
        // unity.script.compile's rows live with T-W4.6-15's compile-boundary
        // machinery; this table covers the other eleven.

        internal static readonly string[] IdempotentKeys =
        {
            "scene.open", "scene.save", "scene.close",
            "go.set_parent", "transform.set", "property.set",
            "prefab.apply_overrides", "prefab.revert_overrides",
            "asset.create_folder", "asset.save_all",
            "asset.import",
        };

        // The fault-injection coverage manifest names shipped Operation
        // ids ("unity.gameobject.set_parent"); every matrix harness names
        // the shorter keys ("go.set_parent"). The mapping is the identity
        // except for the six keys whose manifest segment differs.
        internal static string MatrixKey(string manifestId) =>
            manifestId.Substring("unity.".Length) switch
            {
                "gameobject.create" => "go.create",
                "gameobject.delete" => "go.delete",
                "gameobject.set_parent" => "go.set_parent",
                "prefab.create_from_gameobject" => "prefab.create_from",
                "asset.create_scriptable_object" => "asset.create_so",
                "script.create_from_template" => "script.template",
                var shortName => shortName,
            };

        // asset.import's deterministic wait seam: the gate file under the
        // probe dir holds every injected step_waiting until a suite (or the
        // verify child) releases it — the waitable resume row that proves
        // Poll continuation without an asynchronous-import race.
        internal static string ImportGatePath =>
            Path.Combine(ProbeDir, "import.gate");

        internal static void ArmImportGate() =>
            File.WriteAllText(ImportGatePath, "go\n", Utf8);

        internal static void ClearImportGate()
        {
            if (File.Exists(ImportGatePath))
            {
                File.Delete(ImportGatePath);
            }
        }

        private sealed class ImportGateCondition : IWaitCondition
        {
            private readonly string _path;

            internal ImportGateCondition(string path) => _path = path;

            public WaitStatus Check(JsonValue token) =>
                File.Exists(_path)
                    ? WaitStatus.Done()
                    : WaitStatus.Pending(token);
        }

        // The 11 Idempotent mutation Operations plus the hold — package
        // views are irrelevant here but RegisterAll already covers the
        // Reconcilable set for the suites that register both.
        // importGatePath overrides the gate file a Waitable asset.import
        // parks on: the in-domain suites use the probe-dir default, the
        // process children a path under the job directory (the clone's
        // Library does not carry the parent's file).
        internal static void RegisterIdempotent(
            RunnerHostFixture fixture, string? importGatePath = null)
        {
            Reg(fixture, new OpenSceneOperation(), 'w');
            Reg(fixture, new SaveSceneOperation(), 'x');
            Reg(fixture, new CloseSceneOperation(), 'y');
            Reg(fixture, new GameObjectSetParentOperation(), 'z');
            Reg(fixture, new TransformSetOperation(), '1');
            Reg(fixture, new PropertySetOperation(), '3');
            Reg(fixture, new PrefabApplyOverridesOperation(), '5');
            Reg(fixture, new PrefabRevertOverridesOperation(), '6');
            Reg(fixture, new CreateFolderOperation(), '7');
            Reg(fixture, new SaveAllOperation(), '8');
            Reg(fixture, new ImportAssetOperation(
                    static p => AssetDatabase.ImportAsset(
                        p, ImportAssetOptions.ForceUpdate),
                    static p => File.Exists(Disk(p)),
                    static p => AssetDatabase.LoadMainAssetAtPath(p),
                    new ImportGateCondition(
                        importGatePath ?? ImportGatePath)), '9');
            Reg(fixture,
                new RunnerHostFixture.ControlledWaitableOperation(HoldOp), '4');
        }

        // The domain-reload boundary of the restart-mode axis: a rebuilt
        // in-memory host over the same store carrying the SAME Editor
        // session id — every projection is rebuilt from the journal while
        // session-bound evidence stays provable, exactly the §F4 semantics
        // of a reload that never crosses sessions.
        internal static OpWeaveRunnerHost SameSessionHost(
            RunnerHostFixture fixture) =>
            new OpWeaveRunnerHost(
                fixture.Root,
                fixture.SessionId,
                fixture.Clock,
                fixture.Editor,
                () => fixture.LoadSettings(),
                () => fixture.Snapshot(),
                host => new RequirementEvaluatorAdapter(
                    fixture.LiveRequirements
                        ? new EditorRequirementEvaluator(
                            () => host.ActiveRunAllowedPaths ??
                                fixture.AllowedPaths)
                        : new EditorRequirementEvaluator(
                            fixture.Editor,
                            fixture.Probe,
                            () => host.ActiveRunAllowedPaths ??
                                fixture.AllowedPaths,
                            guid => fixture.GuidPaths.TryGetValue(
                                guid, out var p) ? p : "",
                            path => fixture.LoadedScenes.Contains(path),
                            _ => false,
                            (_, _) => false)),
                EditorUndoScope.Open,
                () => fixture.OpWeaveBusy,
                () => fixture.IsBatchMode,
                50,
                fixture.ExtraGates,
                fixture.ReleaseDispatcher,
                debugLogging: () =>
                    fixture.LoadSettings() is { Ok: true, Value: { } s } &&
                        s.DebugLogging,
                monotonicTimerFactory: fixture.MonotonicTimerFactory,
                captureEnvironment: TestEnvironment.Capture);

        // The per-Operation spec table of the Idempotent set — the same
        // MatrixOp shape the §F5 cases drive, but the declared policy makes
        // every interruption verdict uniform: a bare step_started tail is
        // always re-executed (Reexec), and Applied/Unapply describe the
        // world assertions proving exactly-once, never-duplicated effects.
        internal static MatrixOp MutSpec(string key)
        {
            switch (key)
            {
                case "scene.open":
                {
                    var path = P(key, "Opened.unity");
                    return new MatrixOp
                    {
                        Key = key, OpId = OpenSceneOperation.OperationId,
                        Seed = 'w',
                        Prep = () =>
                        {
                            EnsureFolder(
                                Path.GetDirectoryName(path)!.Replace('\\', '/'));
                            var s = EditorSceneManager.NewScene(
                                NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                            EditorSceneManager.SaveScene(s, path);
                            EditorSceneManager.CloseScene(s, true);
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["path"] = Cst("\"" + path + "\""),
                            ["mode"] = Cst("\"additive\""),
                        },
                        Outputs = Out(("scene", "unity.SceneRef")),
                        Applied = () => Assert.IsTrue(
                            SceneManager.GetSceneByPath(path).isLoaded,
                            "scene.open did not load its scene"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () =>
                        {
                            var s = SceneManager.GetSceneByPath(path);
                            if (s.isLoaded)
                            {
                                EditorSceneManager.CloseScene(s, true);
                            }
                        },
                        AfterC1 = () => Assert.IsTrue(
                            SceneManager.GetSceneByPath(path).isLoaded,
                            "the re-executed scene.open loaded its scene"),
                    };
                }
                case "scene.save":
                {
                    var path = P(key, "ToSave.unity");
                    Scene target = default;
                    return new MatrixOp
                    {
                        Key = key, OpId = SaveSceneOperation.OperationId,
                        Seed = 'x',
                        Prep = () =>
                        {
                            EnsureFolder(
                                Path.GetDirectoryName(path)!.Replace('\\', '/'));
                            target = EditorSceneManager.NewScene(
                                NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                            EditorSceneManager.SaveScene(target, path);
                            EditorSceneManager.MarkSceneDirty(target);
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["scene"] = Cst(
                                "{\"kind\":\"scene\",\"path\":\"" + path +
                                "\",\"guid\":\"" +
                                AssetDatabase.AssetPathToGUID(path) + "\"}"),
                        },
                        Outputs = Out(("scene", "unity.SceneRef")),
                        Applied = () => Assert.IsFalse(
                            target.isDirty, "scene.save left the scene dirty"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () => EditorSceneManager.MarkSceneDirty(target),
                        AfterC1 = () => Assert.IsFalse(
                            target.isDirty,
                            "the re-executed scene.save saved once more"),
                    };
                }
                case "scene.close":
                {
                    var path = P(key, "ToClose.unity");
                    return new MatrixOp
                    {
                        Key = key, OpId = CloseSceneOperation.OperationId,
                        Seed = 'y',
                        Prep = () =>
                        {
                            EnsureFolder(
                                Path.GetDirectoryName(path)!.Replace('\\', '/'));
                            var s = EditorSceneManager.NewScene(
                                NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                            EditorSceneManager.SaveScene(s, path);
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["scene"] = Cst(
                                "{\"kind\":\"scene\",\"path\":\"" + path +
                                "\",\"guid\":\"" +
                                AssetDatabase.AssetPathToGUID(path) + "\"}"),
                        },
                        Applied = () => Assert.IsFalse(
                            SceneManager.GetSceneByPath(path).isLoaded,
                            "scene.close left the scene loaded"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () =>
                        {
                            if (!SceneManager.GetSceneByPath(path).isLoaded)
                            {
                                EditorSceneManager.OpenScene(
                                    path, OpenSceneMode.Additive);
                            }
                        },
                        AfterC1 = () => Assert.IsFalse(
                            SceneManager.GetSceneByPath(path).isLoaded,
                            "the re-executed scene.close closed once more"),
                    };
                }
                case "go.set_parent":
                {
                    const string childName = "Atf07MMutChild";
                    const string parentName = "Atf07MMutParent";
                    return new MatrixOp
                    {
                        Key = key,
                        OpId = GameObjectSetParentOperation.OperationId,
                        Seed = 'z',
                        Prep = () =>
                        {
                            new GameObject(parentName);
                            new GameObject(childName);
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["target"] = new Constant(new RefResolver().ToRef(
                                FindByName(childName)!, "unity.GameObjectRef")),
                            ["parent"] = new Constant(new RefResolver().ToRef(
                                FindByName(parentName)!, "unity.GameObjectRef")),
                        },
                        Outputs = Out(("gameObject", "unity.GameObjectRef")),
                        Applied = () => Assert.AreEqual(
                            FindByName(parentName),
                            FindByName(childName)!.transform.parent?.gameObject,
                            "go.set_parent did not reparent"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () =>
                            FindByName(childName)!.transform.SetParent(null),
                        AfterC1 = () => Assert.AreEqual(
                            1, CountByName(childName),
                            "no duplicate child object"),
                    };
                }
                case "transform.set":
                {
                    const string name = "Atf07MMutTransform";
                    return new MatrixOp
                    {
                        Key = key, OpId = TransformSetOperation.OperationId,
                        Seed = '1',
                        Prep = () => new GameObject(name),
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["target"] = new Constant(new RefResolver().ToRef(
                                FindByName(name)!, "unity.GameObjectRef")),
                            ["position"] = Cst("{\"x\":3,\"y\":2,\"z\":1}"),
                            ["space"] = Cst("\"world\""),
                        },
                        Outputs = Out(),
                        Applied = () => Assert.AreEqual(
                            3f, FindByName(name)!.transform.position.x, 0.001f,
                            "transform.set did not move the target"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () => FindByName(name)!.transform.position =
                            Vector3.zero,
                        AfterC1 = () => Assert.AreEqual(
                            3f, FindByName(name)!.transform.position.x, 0.001f,
                            "the re-executed transform.set holds the position"),
                    };
                }
                case "property.set":
                {
                    const string name = "Atf07MMutProp";
                    const string renamed = "Atf07MMutPropSet";
                    return new MatrixOp
                    {
                        Key = key, OpId = PropertySetOperation.OperationId,
                        Seed = '3',
                        Prep = () => new GameObject(name),
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["target"] = new Constant(new RefResolver().ToRef(
                                FindByName(name)!, "unity.GameObjectRef")),
                            ["propertyPath"] = Cst("\"m_Name\""),
                            ["value"] = Cst("\"" + renamed + "\""),
                        },
                        Outputs = Out(),
                        Applied = () => Assert.IsNotNull(
                            FindByName(renamed), "property.set did not rename"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () =>
                            FindByName(renamed)!.name = name,
                        AfterC1 = () => Assert.AreEqual(
                            1, CountByName(renamed),
                            "no duplicate — one renamed object"),
                    };
                }
                case "prefab.apply_overrides":
                {
                    const string name = "Atf07MMutApply";
                    // SaveAsPrefabAsset names the saved prefab ROOT after
                    // the destination file (PrefabContentFingerprint), so
                    // the file basename must equal the instance name —
                    // an instance from it carries the file's name and
                    // FindByName(name) is the lookup the lambdas use.
                    // The override is an added Component — the instance
                    // root's transform position/rotation and root name are
                    // Unity's "default overrides" that ApplyPrefabInstance
                    // and RevertPrefabInstance explicitly never touch, so
                    // a position arrange would leave both Operations with
                    // nothing real to do.
                    var prefabPath = P(key, name + ".prefab");
                    return new MatrixOp
                    {
                        Key = key,
                        OpId = PrefabApplyOverridesOperation.OperationId,
                        Seed = '5',
                        Prep = () =>
                        {
                            CreatePrefab(prefabPath, name);
                            var inst = (GameObject)PrefabUtility
                                .InstantiatePrefab(
                                    AssetDatabase.LoadAssetAtPath<GameObject>(
                                        prefabPath));
                            inst.AddComponent<BoxCollider>();
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["instance"] = new Constant(new RefResolver().ToRef(
                                FindByName(name)!, "unity.PrefabInstanceRef")),
                        },
                        Outputs = Out(("prefab", "unity.PrefabAssetRef")),
                        Applied = () => Assert.IsNotNull(
                            AssetDatabase.LoadAssetAtPath<GameObject>(
                                prefabPath).GetComponent<BoxCollider>(),
                            "apply_overrides did not write back"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        // The unapplied world = the asset without the
                        // write-back: a contents round-trip strips the
                        // applied Component off the Prefab (the instance's
                        // linkage survives the reload), then the added
                        // Component is restored on the instance itself —
                        // whether the asset edit already made it an
                        // override again or removed it outright, the
                        // pre-state holds exactly: no Component in the
                        // asset, one added Component on the instance.
                        Unapply = () =>
                        {
                            var contents =
                                PrefabUtility.LoadPrefabContents(prefabPath);
                            var collider =
                                contents.GetComponent<BoxCollider>();
                            if (collider != null)
                            {
                                UnityEngine.Object.DestroyImmediate(collider);
                            }
                            PrefabUtility.SaveAsPrefabAsset(
                                contents, prefabPath);
                            PrefabUtility.UnloadPrefabContents(contents);
                            var inst = FindByName(name)!;
                            if (inst.GetComponent<BoxCollider>() == null)
                            {
                                inst.AddComponent<BoxCollider>();
                            }
                        },
                        AfterC1 = () => Assert.IsNotNull(
                            AssetDatabase.LoadAssetAtPath<GameObject>(
                                prefabPath).GetComponent<BoxCollider>(),
                            "the re-executed apply_overrides wrote back once"),
                    };
                }
                case "prefab.revert_overrides":
                {
                    const string name = "Atf07MMutRevert";
                    // Same SaveAsPrefabAsset rule as apply_overrides:
                    // the saved root takes the FILE's name, so the file
                    // is named for the instance the lambdas look up — and
                    // the same added-Component override: the root's
                    // transform is a default override RevertPrefabInstance
                    // never reverts, so the arranged override must be one
                    // the Operation can really undo.
                    var prefabPath = P(key, name + ".prefab");
                    return new MatrixOp
                    {
                        Key = key,
                        OpId = PrefabRevertOverridesOperation.OperationId,
                        Seed = '6',
                        Prep = () =>
                        {
                            CreatePrefab(prefabPath, name);
                            var inst = (GameObject)PrefabUtility
                                .InstantiatePrefab(
                                    AssetDatabase.LoadAssetAtPath<GameObject>(
                                        prefabPath));
                            inst.AddComponent<BoxCollider>();
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["instance"] = new Constant(new RefResolver().ToRef(
                                FindByName(name)!, "unity.PrefabInstanceRef")),
                        },
                        Outputs = Out(("instance", "unity.PrefabInstanceRef")),
                        Applied = () => Assert.IsNull(
                            FindByName(name)!.GetComponent<BoxCollider>(),
                            "revert_overrides did not reset the instance"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        // The pre-state restored: the reverted instance
                        // carries the added Component again, ready for
                        // the re-executed revert to remove once more.
                        Unapply = () =>
                            FindByName(name)!.AddComponent<BoxCollider>(),
                        AfterC1 = () => Assert.IsNull(
                            FindByName(name)!.GetComponent<BoxCollider>(),
                            "the re-executed revert_overrides left an " +
                            "added Component behind"),
                    };
                }
                case "asset.create_folder":
                {
                    var path = P(key, "Made");
                    return new MatrixOp
                    {
                        Key = key, OpId = CreateFolderOperation.OperationId,
                        Seed = '7',
                        Prep = () => EnsureFolder(
                            Path.GetDirectoryName(path)!.Replace('\\', '/')),
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["path"] = Cst("\"" + path + "\""),
                        },
                        Outputs = Out(("path", "unity.AssetPath")),
                        Applied = () => Assert.IsTrue(
                            AssetDatabase.IsValidFolder(path),
                            "create_folder did not create the folder"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () => AssetDatabase.DeleteAsset(path),
                        AfterC1 = () => Assert.IsTrue(
                            AssetDatabase.IsValidFolder(path),
                            "the re-executed create_folder left exactly the one folder"),
                    };
                }
                case "asset.save_all":
                    return new MatrixOp
                    {
                        Key = key, OpId = SaveAllOperation.OperationId,
                        Seed = '8',
                        Outputs = Out(),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                    };
                case "asset.import":
                {
                    var path = P(key, "Imported.txt");
                    return new MatrixOp
                    {
                        Key = key, OpId = ImportAssetOperation.OperationId,
                        Seed = '9',
                        Prep = () =>
                        {
                            EnsureFolder(
                                Path.GetDirectoryName(path)!.Replace('\\', '/'));
                            File.WriteAllText(
                                Disk(path), "atf07 fault-matrix import\n");
                        },
                        Inputs = () => new Dictionary<string, InputSource>
                        {
                            ["path"] = Cst("\"" + path + "\""),
                        },
                        Outputs = Out(("asset", "unity.AssetRef<unity.Object>")),
                        Applied = () => Assert.IsNotNull(
                            AssetDatabase.LoadMainAssetAtPath(path),
                            "asset.import did not import"),
                        C1 = MatrixVerdict.Reexec,
                        C2 = MatrixVerdict.Reexec,
                        Unapply = () => AssetDatabase.DeleteAsset(path),
                    };
                }
            }
            throw new ArgumentOutOfRangeException(nameof(key), key);
        }

        // The restart child's arrange for the Idempotent keys: the
        // [op -> hold] step list at the Idempotent policy — the same
        // shape ArrangeSteps produces for the Reconcilable set. World
        // prep is the caller's: the fault children prep once per key, not
        // once per parked fault Run.
        internal static (PlanStep[] steps, Action<string>? bind)
            MutArrangeSteps(string key)
        {
            var op = MutSpec(key);
            return (new[]
            {
                Step(0, "s", op.OpId, op.Seed, next: 1,
                    idempotency: Idempotency.Idempotent,
                    inputs: op.Inputs(), outputTypes: op.Outputs),
            }, null);
        }

        private static Dictionary<string, string> Out(
            params (string, string)[] p) =>
            p.ToDictionary(x => x.Item1, x => x.Item2);
    }
}
