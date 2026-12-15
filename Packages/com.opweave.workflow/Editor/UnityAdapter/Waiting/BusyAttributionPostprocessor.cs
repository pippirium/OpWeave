#nullable enable

using UnityEditor;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// The §G4 attribution half of the import report: Unity reports every
    /// asset import, deletion and move through
    /// <c>AssetPostprocessor.OnPostprocessAllAssets</c> — the same callback
    /// <see cref="AssetChangePostprocessor"/> rides for §F7 — and this is
    /// the busy-attribution listener for it. A batch whose paths the open
    /// windows cannot explain degrades them to unknown (the cause can no
    /// longer be separated); a covered batch adds no evidence either way.
    /// </summary>
    /// <remarks>
    /// Kept deliberately separate from the §F7 recorder: the change-list
    /// attribution owns which Run a change is recorded on, this listener
    /// owns whether a busy period stays provably OpWeave-caused — the two
    /// never share a judgement. Nothing here may throw into the import
    /// pipeline.
    /// </remarks>
    internal sealed class BusyAttributionPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            try
            {
                BusyAttribution.OnAssetChanges(
                    importedAssets, deletedAssets, movedAssets, movedFromAssetPaths);
            }
            catch (System.Exception)
            {
                // An attribution fault must never reach the import
                // pipeline — the windows degrade on their own evidence
                // alone; the next unexplained batch degrades them anyway.
            }
        }
    }
}
