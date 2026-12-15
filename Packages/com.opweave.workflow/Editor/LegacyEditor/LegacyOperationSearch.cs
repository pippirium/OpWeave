#nullable enable

// T-W5.1-05 [Edit] production: the §H9 仕様 3 Operation search-and-add
// backend — the §C6 search over the published Registry snapshot,
// Japanese and English alike, with each result's origin carried for
// display, plus the StartNode candidate rule of §H9 仕様 2 and the
// document-unique node-id generation of §H9 仕様 4.

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.Core.Search;
using OpWeave.UnityAdapter;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The document lane's §C6 picker backend — the same
    /// <see cref="OperationSearchService"/> the Graph Toolkit lane drives,
    /// over the same atomic publication point
    /// (<see cref="RegistryPublication.Shared"/>), so the candidates a
    /// window offers are exactly what its document can attach. Before the
    /// first §C3 build publishes, the page is empty rather than an error:
    /// a picker shows no candidates.
    /// </summary>
    internal static class LegacyOperationSearch
    {
        /// <summary>
        /// The caller's §C6 item-5 default language — the settings file's
        /// <c>agentLanguage</c>; a missing or rejected settings load leaves
        /// the service its English default. Tests substitute a fixed value.
        /// </summary>
        internal static Func<string?> DefaultLanguage =
            () => OpWeaveSettingsLoader.Load() is { Ok: true, Value: { } settings }
                ? settings.AgentLanguage
                : null;

        /// <summary>Restores the production bindings (test teardown).</summary>
        internal static void ResetSearchTestState()
        {
            DefaultLanguage =
                () => OpWeaveSettingsLoader.Load() is
                    { Ok: true, Value: { } settings }
                    ? settings.AgentLanguage
                    : null;
        }

        /// <summary>
        /// Runs the SPEC §C6 search for <paramref name="request"/> over the
        /// current snapshot: filters and ranking are
        /// <see cref="OperationSearchService"/>'s own, and each item's
        /// <see cref="RegisteredOperation"/> carries the
        /// <see cref="OpWeave.Core.Registry.OperationOrigin"/> the picker
        /// displays (§H9 仕様 3's origin display).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        internal static Result<OperationSearchPage> Search(
            OperationSearchRequest request)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            var snapshot = LegacyJsonSync.RegistrySnapshot;
            if (snapshot is null)
            {
                return Result<OperationSearchPage>.Success(
                    new OperationSearchPage(
                        Array.Empty<OperationSearchResult>(), null));
            }
            return new OperationSearchService(snapshot)
                .SearchOperations(request, DefaultLanguage());
        }

        /// <summary>
        /// The §H9 仕様 2 candidate set for <paramref name="document"/>'s
        /// window: the search page minus <c>core.start</c> while the
        /// document already carries one — the picker can only offer a
        /// start node the document is missing (OD-11). A document with
        /// zero start nodes sees <c>core.start</c> normally.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static Result<OperationSearchPage> AddCandidates(
            OperationSearchRequest request, WorkflowDocument document)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            var page = Search(request);
            if (!page.Ok || page.Value is null ||
                LegacyDocumentEdits.StartCount(document) == 0)
            {
                return page;
            }
            var items = new List<OperationSearchResult>(page.Value.Items.Count);
            foreach (var item in page.Value.Items)
            {
                if (!string.Equals(
                    item.Operation.Descriptor.Id,
                    LegacyDocumentEdits.StartOperationId,
                    StringComparison.Ordinal))
                {
                    items.Add(item);
                }
            }
            return Result<OperationSearchPage>.Success(
                new OperationSearchPage(items, page.Value.NextOffset),
                page.Diagnostics);
        }
    }
}
