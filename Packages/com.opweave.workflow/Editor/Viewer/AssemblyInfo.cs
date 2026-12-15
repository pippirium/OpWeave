#nullable enable

using System.Runtime.CompilerServices;

// The EditMode test assembly binds a fixture runner host into the window
// through the internal source seam; the public surface stays the SPEC §H5
// one.
[assembly: InternalsVisibleTo("OpWeave.UnityAdapter.Tests")]
// T-W5.1-06: test-only access so the legacy lane's owner-clarified
// reject-to-Cancelled regression drives the actual Run Viewer panel; no
// production or public API.
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor.Tests")]
