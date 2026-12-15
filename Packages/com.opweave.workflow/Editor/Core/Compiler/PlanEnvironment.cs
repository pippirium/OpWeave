#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// The six Unity environment identifiers of SPEC §0.6 SG-11, supplied to
    /// the Build Plan stage by the injected <see cref="IPlanProvenance"/>:
    /// <see cref="UnityVersion"/> is the full Application.unityVersion,
    /// <see cref="EditorOS"/> is Windows/macOS/Linux,
    /// <see cref="ActiveBuildTarget"/> the Unity enum name,
    /// <see cref="ScriptingBackend"/> and
    /// <see cref="ApiCompatibilityLevel"/> the target PlayerSettings values,
    /// and <see cref="ScriptingDefineSymbols"/> the effective define list —
    /// deduplicated and Ordinal-sorted by this record. A value the provider
    /// cannot obtain is never an empty-string default: the provider returns a
    /// failed <see cref="Result{T}"/> and no Plan is created (SPEC §0.6 SG-11).
    /// </summary>
    public sealed record PlanEnvironment(
        string UnityVersion,
        string EditorOS,
        string ActiveBuildTarget,
        string ScriptingBackend,
        string ApiCompatibilityLevel,
        IReadOnlyList<string> ScriptingDefineSymbols)
    {
        /// <summary>The full Unity version string (e.g. <c>"6000.0.85f1"</c>).</summary>
        public string UnityVersion { get; init; } =
            Check(UnityVersion, nameof(UnityVersion));

        /// <summary><c>"Windows"</c>, <c>"macOS"</c> or <c>"Linux"</c>.</summary>
        public string EditorOS { get; init; } =
            Check(EditorOS, nameof(EditorOS));

        /// <summary>The active build target's Unity enum name.</summary>
        public string ActiveBuildTarget { get; init; } =
            Check(ActiveBuildTarget, nameof(ActiveBuildTarget));

        /// <summary>The target PlayerSettings scripting backend value.</summary>
        public string ScriptingBackend { get; init; } =
            Check(ScriptingBackend, nameof(ScriptingBackend));

        /// <summary>The target PlayerSettings API compatibility level.</summary>
        public string ApiCompatibilityLevel { get; init; } =
            Check(ApiCompatibilityLevel, nameof(ApiCompatibilityLevel));

        private readonly IReadOnlyList<string> _defines = CheckDefines(ScriptingDefineSymbols);

        /// <summary>The define symbols, deduplicated and Ordinal-sorted (SPEC §0.6 SG-11).</summary>
        public IReadOnlyList<string> ScriptingDefineSymbols
        {
            get => _defines;
            init => _defines = CheckDefines(value);
        }

        // The SG-12 planHashInput member shape. Kept on the value type itself
        // so Plan creation and recovery comparison cannot drift into two
        // serializations of the same six identifiers.
        internal JObject ToPlanHashInputObject()
        {
            var defines = new JArray();
            foreach (var define in ScriptingDefineSymbols)
            {
                defines.Add(define);
            }
            return new JObject
            {
                ["unityVersion"] = UnityVersion,
                ["editorOS"] = EditorOS,
                ["activeBuildTarget"] = ActiveBuildTarget,
                ["scriptingBackend"] = ScriptingBackend,
                ["apiCompatibilityLevel"] = ApiCompatibilityLevel,
                ["scriptingDefineSymbols"] = defines,
            };
        }

        private static string Check(string value, string name) =>
            string.IsNullOrEmpty(value)
                ? throw new ArgumentException(
                    "A required environment identifier must not be null or empty; " +
                    "return a failed Result instead (SPEC §0.6 SG-11).", name)
                : value;

        private static IReadOnlyList<string> CheckDefines(IReadOnlyList<string> defines)
        {
            var deduped = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var define in ReadOnlyCollections.CopyList(defines))
            {
                if (string.IsNullOrEmpty(define))
                {
                    throw new ArgumentException(
                        "A define symbol must not be null or empty.",
                        nameof(ScriptingDefineSymbols));
                }
                deduped.Add(define);
            }
            var list = new List<string>(deduped.Count);
            list.AddRange(deduped);
            return ReadOnlyCollections.CopyList(list);
        }
    }

    internal enum PlanEnvironmentComparison
    {
        Match,
        Mismatch,
        PersistedInvalid,
    }

    // SPEC §F4 item 2 (2026-12-07): key-by-key comparison of the persisted
    // SG-11 identifiers with the current normalized capture. Equality is the
    // Canonical JSON UTF-8 byte sequence of each value — no case folding,
    // version relaxation, subset match or define-order interpretation.
    internal static class PlanEnvironmentComparer
    {
        private const string EnvironmentIdentifiersMember = "environmentIdentifiers";
        private const string UnityVersionMember = "unityVersion";
        private const string EditorOSMember = "editorOS";
        private const string ActiveBuildTargetMember = "activeBuildTarget";
        private const string ScriptingBackendMember = "scriptingBackend";
        private const string ApiCompatibilityLevelMember = "apiCompatibilityLevel";
        private const string ScriptingDefineSymbolsMember = "scriptingDefineSymbols";

        private static readonly string[] s_keys =
        {
            UnityVersionMember,
            EditorOSMember,
            ActiveBuildTargetMember,
            ScriptingBackendMember,
            ApiCompatibilityLevelMember,
            ScriptingDefineSymbolsMember,
        };

        private static readonly HashSet<string> s_keySet =
            new HashSet<string>(s_keys, StringComparer.Ordinal);

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false, true);

        internal static PlanEnvironmentComparison Compare(
            JsonValue planHashInput, PlanEnvironment current)
        {
            if (planHashInput.ToToken() is not JObject input ||
                input[EnvironmentIdentifiersMember] is not JObject persisted ||
                !HasPersistedShape(persisted))
            {
                return PlanEnvironmentComparison.PersistedInvalid;
            }

            var currentJson = current.ToPlanHashInputObject();
            for (var i = 0; i < s_keys.Length; i++)
            {
                if (!SameCanonicalUtf8(persisted[s_keys[i]]!, currentJson[s_keys[i]]!))
                {
                    return PlanEnvironmentComparison.Mismatch;
                }
            }
            return PlanEnvironmentComparison.Match;
        }

        // The shape PlanJsonCodec already enforces on the persistence boundary.
        // Recovery keeps the distinction explicit: malformed persisted data is
        // Plan inconsistency (OW-STORE-002), never an environment mismatch.
        private static bool HasPersistedShape(JObject persisted)
        {
            foreach (var property in persisted.Properties())
            {
                if (!s_keySet.Contains(property.Name))
                {
                    return false;
                }
            }
            for (var i = 0; i < s_keys.Length; i++)
            {
                var key = s_keys[i];
                if (key == ScriptingDefineSymbolsMember)
                {
                    continue;
                }
                if (persisted[key] is not JValue value ||
                    value.Type != JTokenType.String ||
                    value.Value is not string text || text.Length == 0)
                {
                    return false;
                }
            }
            if (persisted[ScriptingDefineSymbolsMember] is not JArray defines)
            {
                return false;
            }
            foreach (var define in defines)
            {
                if (define is not JValue value ||
                    value.Type != JTokenType.String ||
                    value.Value is not string text || text.Length == 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool SameCanonicalUtf8(JToken first, JToken second)
        {
            var firstBytes = s_utf8.GetBytes(CanonicalJson.Serialize(first));
            var secondBytes = s_utf8.GetBytes(CanonicalJson.Serialize(second));
            if (firstBytes.Length != secondBytes.Length)
            {
                return false;
            }
            for (var i = 0; i < firstBytes.Length; i++)
            {
                if (firstBytes[i] != secondBytes[i])
                {
                    return false;
                }
            }
            return true;
        }
    }
}
