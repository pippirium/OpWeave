#nullable enable

using System;
using System.IO;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Persistence;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// Reads the saved child workflow files of one Unity project (SPEC §D9
    /// items 1 and 4). A path always starts at the project root, wherever the
    /// parent workflow comes from, and unsaved edits are not seen.
    /// </summary>
    /// <remarks>
    /// Every rule here judges the file that was actually opened, after the
    /// operating system resolved links, letter case and short names. The spelling
    /// of the path therefore cannot reach a file the rules refuse, and one file
    /// has one canonical path. Packages outside the project folder (the package
    /// cache, <c>file:</c> references) have no file below <c>Packages/</c>, so
    /// their workflows do not resolve.
    /// </remarks>
    internal sealed class ProjectChildWorkflows : IChildWorkflowSource
    {
        private readonly JsonSaveCoordinator _project;

        /// <exception cref="ArgumentException"><paramref name="projectRoot"/> is null or empty.</exception>
        internal ProjectChildWorkflows(string projectRoot)
        {
            _project = new JsonSaveCoordinator(projectRoot);
        }

        /// <inheritdoc/>
        public Result<ChildWorkflowText> Read(string workflowPath)
        {
            var opened = _project.OpenOwnedFile(workflowPath, out var stream);
            if (stream is null)
            {
                return Failure(opened.Status == PathResolveStatus.Refused
                    ? "The path leads outside the project."
                    : "The file does not exist or cannot be opened.");
            }
            using (stream)
            {
                var path = opened.ResolvedPath!
                    .Substring(_project.ResolvedProjectRoot.Length + 1)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (!IsWorkflowPath(path))
                {
                    return Failure(
                        "The path leads to a file that is not an .opweave.json file below " +
                        "the project's Assets/ or Packages/ folder.");
                }
                try
                {
                    // The decoding File.ReadAllText gives the parent file.
                    using var reader = new StreamReader(
                        stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    return Result<ChildWorkflowText>.Success(
                        new ChildWorkflowText(path, reader.ReadToEnd()));
                }
                catch (Exception e) when (
                    e is IOException || e is UnauthorizedAccessException ||
                    e is NotSupportedException)
                {
                    return Failure("The file cannot be read.");
                }
            }
        }

        // A ':' names an alternate data stream of a Windows file, not a file. Not
        // every runtime refuses to open one.
        private static bool IsWorkflowPath(string path) =>
            (path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) &&
            path.EndsWith(".opweave.json", StringComparison.OrdinalIgnoreCase) &&
            path.IndexOf(':') < 0;

        private static Result<ChildWorkflowText> Failure(string message) =>
            Result<ChildWorkflowText>.Failure(
                ErrorCodes.Create(ErrorCodes.OW_VAL_016, message));
    }
}
