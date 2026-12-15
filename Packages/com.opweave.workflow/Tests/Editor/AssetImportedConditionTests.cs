#nullable enable

// T-W2.7-02 [Edit] tests: local:T-W2.7-02:asset-import-wait for the SPEC §G4
// AssetImported condition itself — Done when the Editor is not updating and
// every path loads through LoadMainAssetAtPath, Failed with OW-UNITY-008
// after three consecutive null loads while not updating, and never a verdict
// while the Editor is updating. Every check runs through the seam
// constructor, so the streak, the isUpdating gate and the import-error
// attachment are proven deterministically; the resume-token-only restore —
// the §G4 contract — is proven by handing a Pending token to a fresh
// condition instance. The T-W2.7-08 cases pin the SPEC §F6 strict path
// attribution: sibling-prefix mentions are never attached, genuine
// delimited mentions still are, and the token fold stays bounded.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.UnityAdapter;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// SPEC §G4 <c>AssetImported(paths)</c>: the completion and failure
    /// judgements of the asset-import wait condition.
    /// </summary>
    internal sealed class AssetImportedConditionTests
    {
        private const string PathA = "Assets/Probe/a.txt";
        private const string PathB = "Assets/Probe/b.txt";

        private static readonly IReadOnlyList<string> NoErrors =
            Array.Empty<string>();

        private static UnityEngine.Object Loaded() =>
            ScriptableObject.CreateInstance<ProbeAsset>();

        private static AssetImportedCondition Condition(
            Func<bool>? isUpdating = null,
            Func<string, UnityEngine.Object?>? load = null,
            Func<IReadOnlyList<string>>? errors = null) =>
            new AssetImportedCondition(
                isUpdating ?? (() => false),
                load ?? (_ => Loaded()),
                errors ?? (() => NoErrors));

        private static JsonValue Token(
            string path = PathA, int nulls = 0, params string[] errors)
        {
            var parsed = JsonValue.Parse(
                "{\"paths\":[\"" + path + "\"],\"nulls\":" + nulls +
                ",\"errors\":[" + string.Join(
                    ",", Array.ConvertAll(errors, e => "\"" + e + "\"")) + "]}");
            Assert.That(parsed.Ok, Is.True, "the fixture token must parse");
            return parsed.Value!;
        }

        // SPEC §G4 failure column: while the Editor is updating a null load
        // is the import still running, so no check is judged at all — the
        // token's streak is handed back unchanged.
        [Test]
        public void Check_WhileUpdating_StaysPendingAndDoesNotCountNulls()
        {
            var condition = Condition(isUpdating: () => true, load: _ => null);

            var first = condition.Check(Token());
            var second = condition.Check(first.ResumeToken!);
            var third = condition.Check(second.ResumeToken!);

            foreach (var status in new[] { first, second, third })
            {
                Assert.That(status.Kind, Is.EqualTo(WaitStatusKind.Pending));
                var token = status.ResumeToken!.ToToken();
                Assert.That((int?)token["nulls"], Is.EqualTo(0),
                    "an updating check is never a null-load check");
            }
        }

        // SPEC §G4 completion column: !isUpdating and every path loads.
        [Test]
        public void Check_AllPathsLoad_IsDone()
        {
            var condition = Condition();
            var token = AssetImportedCondition.InitialToken(new[] { PathA, PathB });

            var status = condition.Check(token);

            Assert.That(status.Kind, Is.EqualTo(WaitStatusKind.Done));
        }

        [Test]
        public void Check_OnePathStillMissing_StaysPending()
        {
            var loaded = new HashSet<string>(StringComparer.Ordinal) { PathA };
            var condition = Condition(load: path => loaded.Contains(path) ? Loaded() : null);
            var token = AssetImportedCondition.InitialToken(new[] { PathA, PathB });

            var status = condition.Check(token);

            Assert.That(status.Kind, Is.EqualTo(WaitStatusKind.Pending));
            Assert.That((int?)status.ResumeToken!.ToToken()["nulls"], Is.EqualTo(1));
        }

        // SPEC §G4 failure column: !isUpdating and null three checks in a
        // row → OW-UNITY-008 with the step's import errors attached.
        [Test]
        public void Check_ThreeConsecutiveNulls_FailsWithOwUnity008()
        {
            var condition = Condition(load: _ => null);

            var first = condition.Check(Token());
            var second = condition.Check(first.ResumeToken!);
            var third = condition.Check(second.ResumeToken!);

            Assert.That(first.Kind, Is.EqualTo(WaitStatusKind.Pending));
            Assert.That(second.Kind, Is.EqualTo(WaitStatusKind.Pending));
            Assert.That((int?)second.ResumeToken!.ToToken()["nulls"], Is.EqualTo(2));
            Assert.That(third.Kind, Is.EqualTo(WaitStatusKind.Failed));
            Assert.That(third.Error!.Code, Is.EqualTo(ErrorCodes.OW_UNITY_008));
            Assert.That(third.Error.Severity, Is.EqualTo(Severity.Error));
        }

        // An updating check between null loads is not a loaded check — it
        // neither counts nor breaks the consecutive streak.
        [Test]
        public void Check_UpdatingBetweenNulls_KeepsTheStreakAlive()
        {
            var updating = false;
            var condition = Condition(isUpdating: () => updating, load: _ => null);

            var first = condition.Check(Token());
            updating = true;
            var held = condition.Check(first.ResumeToken!);
            updating = false;
            var second = condition.Check(held.ResumeToken!);
            var third = condition.Check(second.ResumeToken!);

            Assert.That(held.Kind, Is.EqualTo(WaitStatusKind.Pending));
            Assert.That((int?)held.ResumeToken!.ToToken()["nulls"], Is.EqualTo(1),
                "the updating check left the streak untouched");
            Assert.That(second.Kind, Is.EqualTo(WaitStatusKind.Pending));
            Assert.That((int?)second.ResumeToken!.ToToken()["nulls"], Is.EqualTo(2),
                "the streak resumes counting where the updating check left it");
            Assert.That(third.Kind, Is.EqualTo(WaitStatusKind.Failed));
        }

        // SPEC §G4 "条件は resumeToken だけから復元できる": a condition
        // built in a fresh domain — a brand-new instance — continues the
        // streak the token carries; nothing else needs to survive.
        [Test]
        public void Check_FreshInstanceContinuesTheStreakFromTheTokenAlone()
        {
            var first = Condition(load: _ => null).Check(Token());
            var second = Condition(load: _ => null).Check(first.ResumeToken!);

            var restored = Condition(load: _ => null);
            var third = restored.Check(second.ResumeToken!);

            Assert.That(third.Kind, Is.EqualTo(WaitStatusKind.Failed),
                "a fresh condition must reach the verdict the lost instance had earned");
            Assert.That(third.Error!.Code, Is.EqualTo(ErrorCodes.OW_UNITY_008));
        }

        // SPEC §G4 "ステップ中のインポートエラーを添付": error entries that
        // name a waited path are folded into the token and attached to the
        // OW-UNITY-008 hint; unrelated entries never reach it.
        [Test]
        public void Check_AttachesCapturedImportErrorsToTheFailure()
        {
            var reported = new[]
            {
                "Asset import failed for '" + PathA + "' - bad bytes",
                "An unrelated error about something else",
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var token = Token();
            for (var i = 0; i < AssetImportedCondition.MaxConsecutiveNulls - 1; i++)
            {
                var status = condition.Check(token);
                Assert.That(status.Kind, Is.EqualTo(WaitStatusKind.Pending));
                token = status.ResumeToken!;
            }

            var pending = token.ToToken();
            var folded = (JArray)pending["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(1));
            Assert.That((string?)folded[0], Is.EqualTo(reported[0]),
                "only the error naming the waited path is folded into the token");

            var verdict = condition.Check(token);
            Assert.That(verdict.Kind, Is.EqualTo(WaitStatusKind.Failed));
            Assert.That(verdict.Error!.Hint, Does.Contain("bad bytes"));
            Assert.That(verdict.Error.Hint, Does.Not.Contain("unrelated"));
        }

        // ── T-W2.7-08: strict path attribution (SPEC §F6) ────────────────

        // SPEC §F6 (2026-11-27 owner decision OD-09): path attribution is a
        // normalized exact match or strict containment under the platform
        // case rules — raw substring matching is forbidden because a
        // sibling asset whose name merely extends the waited path is a
        // different asset: a.txt.bak, a.txt2 and a.txt/… name none of the
        // a.txt wait's errors.
        [Test]
        public void Check_SiblingPrefixCollision_IsNotAttached()
        {
            var reported = new[]
            {
                "Asset import failed for '" + PathA + ".bak' - sibling extension",
                "Asset import failed for '" + PathA + "2' - sibling name",
                "Asset import failed for '" + PathA + "/inner.txt' - child path",
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Is.Empty,
                "a waited path that is only a prefix of a longer sibling path " +
                "is not this wait's evidence");
        }

        // The same prohibition at the segment level: a waited path extended
        // by a name or separator character — report-final.txt, data_v2.txt,
        // data/… — is a sibling-prefix mention, not an exact one.
        [Test]
        public void Check_SegmentExtendingMentions_AreNotAttached()
        {
            var reported = new[]
            {
                "Asset import failed for 'Assets/Probe/report-final.txt'",
                "Asset import failed for 'Assets/Probe/report_v2.txt'",
                "Asset import failed for 'Assets/Probe/report/deep.txt'",
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token("Assets/Probe/report"));

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Is.Empty);
        }

        // The boundary holds on the left too: a path glued to a longer
        // token — xAssets/Probe/a.txt — is not a mention of the waited path.
        [Test]
        public void Check_PathInsideLongerToken_IsNotAttached()
        {
            var reported = new[] { "junkxAssets/Probe/a.txt - embedded mention" };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Is.Empty);
        }

        // The Windows platform case rule is kept: a differently cased
        // mention of the exact normalized path still attaches — only the
        // path-prefix false positive is removed.
        [Test]
        public void Check_CaseVariantExactPath_StillAttached()
        {
            var reported = new[]
            {
                "Asset import failed for 'ASSETS/PROBE/A.TXT' - cased mention",
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(1));
            Assert.That((string?)folded[0], Is.EqualTo(reported[0]));
        }

        // Case-folding applies to the whole mention, so a differently cased
        // sibling prefix is rejected exactly like the exact-case one.
        [Test]
        public void Check_CaseVariantSiblingPrefix_IsNotAttached()
        {
            var reported = new[]
            {
                "Asset import failed for 'ASSETS/PROBE/A.TXT.BAK' - cased sibling",
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Is.Empty);
        }

        // Positive attachment across the delimiters a Console line uses:
        // quotes, whitespace, colon, comma, brackets and the message end
        // all bound a genuine mention of the waited path.
        [Test]
        public void Check_DelimitedMentions_AreAttached()
        {
            var reported = new[]
            {
                "Asset import failed for '" + PathA + "' - quoted",
                "reason: " + PathA + " colon",
                PathA + " bare-start",
                "list " + PathA + ", " + PathB + " comma",
                "wrap (" + PathA + ") parens",
                "end " + PathA,
            };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(reported.Length));
        }

        // Two waits sharing one capture — the overlapping-imports case:
        // each drains only the errors that strictly name its own path, so
        // a sibling wait's error never lands on the wrong token.
        [Test]
        public void Check_OverlappingWaits_AttachOnlyTheirOwnErrors()
        {
            var sibling = PathA + ".bak";
            var reported = new[]
            {
                "Asset import failed for '" + PathA + "' - first",
                "Asset import failed for '" + sibling + "' - sibling",
            };
            var waitA = Condition(load: _ => null, errors: () => reported);
            var waitSibling = Condition(load: _ => null, errors: () => reported);

            var statusA = waitA.Check(Token());
            var statusSibling = waitSibling.Check(Token(sibling));

            var foldedA = (JArray)statusA.ResumeToken!.ToToken()["errors"]!;
            Assert.That(foldedA, Has.Count.EqualTo(1));
            Assert.That((string?)foldedA[0], Is.EqualTo(reported[0]));
            var foldedSibling = (JArray)statusSibling.ResumeToken!.ToToken()["errors"]!;
            Assert.That(foldedSibling, Has.Count.EqualTo(1));
            Assert.That((string?)foldedSibling[0], Is.EqualTo(reported[1]));
        }

        // The token bound: more than MaxCollectedErrors distinct errors
        // keep only the first eight — deterministic, never unbounded.
        [Test]
        public void Check_MoreDistinctErrorsThanBound_FoldsOnlyTheBound()
        {
            var reported = new List<string>();
            for (var i = 0; i < AssetImportedCondition.MaxCollectedErrors + 2; i++)
            {
                reported.Add("import error " + i + " at '" + PathA + "'");
            }
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(AssetImportedCondition.MaxCollectedErrors));
            Assert.That((string?)folded[0], Is.EqualTo(reported[0]));
            Assert.That(
                (string?)folded[AssetImportedCondition.MaxCollectedErrors - 1],
                Is.EqualTo(reported[AssetImportedCondition.MaxCollectedErrors - 1]),
                "the fold keeps the earliest errors, in capture order");
        }

        // Duplicate lines in the capture fold once — the dedupe applies to
        // repeated reportings of the same error, not only to re-checks.
        [Test]
        public void Check_DuplicateReportedErrors_FoldOnce()
        {
            var line = "import error at '" + PathA + "'";
            var reported = new[] { line, line, "other error at '" + PathA + "'" };
            var condition = Condition(load: _ => null, errors: () => reported);

            var status = condition.Check(Token());

            var folded = (JArray)status.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(2));
        }

        // A malformed paths array — a non-string entry — is refused like
        // any token this condition never wrote; nothing is guessed.
        [Test]
        public void Check_NonStringPathEntry_IsRefused()
        {
            var parsed = JsonValue.Parse("{\"paths\":[42]}");
            Assert.That(parsed.Ok, Is.True);
            var condition = Condition(load: _ => null);

            Assert.Throws<ArgumentException>(() => condition.Check(parsed.Value!));
        }

        // The Waiting-time fold runs the same strict attribution — the
        // queued import's early errors are folded only when they genuinely
        // name the waited path.
        [Test]
        public void InitialToken_SiblingPrefixCollision_NotFolded()
        {
            var reported = new[]
            {
                "Asset import failed for '" + PathA + ".bak' - sibling",
                "Asset import failed for '" + PathA + "' - own error",
            };

            var token = AssetImportedCondition.InitialToken(new[] { PathA }, reported);
            var folded = (JArray)token.ToToken()["errors"]!;

            Assert.That(folded, Has.Count.EqualTo(1));
            Assert.That((string?)folded[0], Is.EqualTo(reported[1]));
        }

        // The fold is monotone: a second check of the same token adds
        // nothing twice and drops nothing already captured.
        [Test]
        public void Check_DoesNotDuplicateCapturedErrors()
        {
            var reported = new[] { "import error at " + PathA };
            var condition = Condition(load: _ => null, errors: () => reported);

            var once = condition.Check(Token());
            var twice = condition.Check(once.ResumeToken!);

            var folded = (JArray)twice.ResumeToken!.ToToken()["errors"]!;
            Assert.That(folded, Has.Count.EqualTo(1));
        }

        // A token this condition never wrote is refused: guessing at a
        // malformed wait state would misjudge the step.
        [Test]
        public void Check_MalformedToken_IsRefused()
        {
            var parsed = JsonValue.Parse("{\"notPaths\":[]}");
            Assert.That(parsed.Ok, Is.True);
            var condition = Condition(load: _ => null);

            Assert.Throws<ArgumentException>(() => condition.Check(parsed.Value!));
        }

        // The fold already runs at Waiting time — the queued import can
        // report its failure before the first Check, and only the token
        // survives a reload — so the same path filter applies there.
        [Test]
        public void InitialToken_FoldsOnlyErrorsNamingAWaitedPath()
        {
            var reported = new[]
            {
                "Asset import failed for '" + PathA + "' - bad bytes",
                "An unrelated error about something else",
            };

            var token = AssetImportedCondition.InitialToken(new[] { PathA }, reported);
            var folded = (JArray)token.ToToken()["errors"]!;

            Assert.That(folded, Has.Count.EqualTo(1));
            Assert.That((string?)folded[0], Is.EqualTo(reported[0]));
        }

        [Test]
        public void InitialToken_CarriesPathsAndAnEmptyStreak()
        {
            var token = AssetImportedCondition.InitialToken(new[] { PathA, PathB });
            var obj = token.ToToken();

            Assert.That(obj["paths"]!.ToObject<string[]>(),
                Is.EqualTo(new[] { PathA, PathB }));
            Assert.That((int?)obj["nulls"], Is.EqualTo(0));
            Assert.That((JArray)obj["errors"]!, Is.Empty);
            Assert.That(AssetImportedCondition.PathsOf(token),
                Is.EqualTo(new[] { PathA, PathB }));
        }
    }
}
