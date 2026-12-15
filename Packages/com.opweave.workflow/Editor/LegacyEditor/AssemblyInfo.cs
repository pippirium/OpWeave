#nullable enable

using System.Runtime.CompilerServices;

// OpWeave.LegacyEditor has no public types (SPEC §0.5, §H9 構成 1) — the
// EditMode test assembly drives the window, the lane adapter and the
// command layer directly through this grant.
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor.Tests")]
