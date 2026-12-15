#nullable enable

using System;
using OpWeave.Core;
using OpWeave.UnityAdapter;
using UnityEngine;

namespace OpWeave.Testing
{
    /// <summary>
    /// The Type Registry snapshot a harness run resolves its ports against.
    /// </summary>
    /// <remarks>
    /// SPEC §0.5 keeps the published <c>Registry</c> behind the Runner host and
    /// out of any test-only assembly's reach, and a contract test must not
    /// inherit whatever the host happened to publish — so the harness builds
    /// its own snapshot through the same SPEC §C3 stages 1–5 the production
    /// rebuild runs, under the §C0.2 <c>auto</c> predicate rather than the
    /// project's DiscoveryMode settings: a harness run must be able to run an
    /// Operation that was never registered — a fixture, an excluded extension —
    /// exactly as <see cref="HarnessOperationSource"/> resolves classes no
    /// snapshot published. The screens the stage applies — provenance, the
    /// stage-3b pre-instantiation manifest gate and Provider ID binding,
    /// eligibility, the §B0.1 collision and base-type rules — are what makes
    /// a custom Type ID resolvable the same way a real run resolves it, so a
    /// custom Operation whose ports declare custom Type IDs is run against
    /// the provider its own package or project ships — the same contract
    /// SPEC §M.6 item 1 holds a standard Operation to. The post-construction
    /// §X.3.2 package re-check does not apply here: it lives in
    /// <see cref="RegistryBuildHost"/>'s publication path, which a harness
    /// snapshot never runs. Rejected definitions are not reported here: the
    /// harness only asks a type id it already found on a Descriptor, and the
    /// §C3 registration is what reports a defective provider.
    /// </remarks>
    internal static class HarnessTypes
    {
        private static ITypeRegistry? s_registry;

        /// <summary>
        /// The built snapshot; created on first use and held for the domain.
        /// A stale or failed scan answers that access with the deterministic
        /// standard set and caches nothing, so the next access retries the
        /// scan once the loaded assemblies settle.
        /// </summary>
        internal static ITypeRegistry Registry
        {
            get
            {
                if (s_registry is { } cached)
                {
                    return cached;
                }
                var built = Build();
                if (built is null)
                {
                    return StandardOnly();
                }
                s_registry = built;
                return built;
            }
        }

        private static ITypeRegistry? Build()
        {
            try
            {
                // T-W2.2-09: the scope shares each
                // CompilationPipeline.GetAssemblies result across the
                // scan's provenance resolutions — the same one-build
                // memoization RegistryBuildHost opens for its duration.
                using var assemblyQueries =
                    EditorAssemblyResolver.OpenCompilationAssemblyScope();
                var build = RegistryTypeStage.Run(
                    RegistryTypeStage.Production(AutoExtensionExclusion.Instance));
                if (build.Types is { } types)
                {
                    return types;
                }
                // Stage 1 refused the scan — a compile is in flight or the
                // domain's last compile failed: the deterministic standard
                // set still answers every standard port for this access,
                // but it is never cached, so the next access retries the
                // scan once the loaded assemblies settle.
                Debug.LogWarning(
                    "OpWeave: the extension type scan is stale (a compile " +
                    "is in flight or the last compile failed); the harness " +
                    "falls back to the standard type set for this access " +
                    "and retries on the next.");
            }
            catch (Exception exception)
            {
                // A contract test of a standard Operation must never die on a
                // defective extension's manifest or provider — the standard
                // set still stands on its own for this access, uncached, so
                // the next access retries the scan.
                Debug.LogWarning(
                    "OpWeave: the extension type scan failed; the harness " +
                    "falls back to the standard type set for this access " +
                    "and retries on the next. " +
                    exception.GetType().Name);
            }
            return null;
        }

        private static ITypeRegistry StandardOnly() =>
            TypeRegistryBuilder.Build(
                new[]
                {
                    new TypeProviderCandidate(
                        CoreTypeProvider.ProviderId,
                        new CoreTypeProvider(),
                        OperationOrigin.Standard),
                    new TypeProviderCandidate(
                        UnityTypeProvider.ProviderId,
                        new UnityTypeProvider(),
                        OperationOrigin.Standard),
                },
                new UnityClassRelationProvider()).Registry;
    }
}
