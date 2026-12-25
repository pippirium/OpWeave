#nullable enable

// T-W2.8-02 [Edit] SPEC §D9 items 1 and 4: which saved file a workflowPath
// names. Every case uses a scratch project, so the current directory (the
// Unity project running the tests) never answers for it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.UnityAdapter;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class ProjectChildWorkflowsTests
    {
        private const string Child = "Assets/Flows/Child.opweave.json";
        private const string NotFound = "The file does not exist or cannot be opened.";
        private const string Outside = "The path leads outside the project.";
        private const string NotAWorkflow =
            "The path leads to a file that is not an .opweave.json file below the " +
            "project's Assets/ or Packages/ folder.";

        private static readonly bool s_windows =
            Application.platform == RuntimePlatform.WindowsEditor;

        private string _scratch = null!;
        private string _project = null!;
        private readonly List<string> _directoryLinks = new List<string>();
        private ProjectChildWorkflows _files = null!;

        [SetUp]
        public void SetUp()
        {
            _scratch = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "OpWeaveChildWorkflowTests",
                "t" + Guid.NewGuid().ToString("N"));
            _project = Path.Combine(_scratch, "project");
            Write(Child, "child");
            _files = new ProjectChildWorkflows(_project);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var link in _directoryLinks)
            {
                Shell(s_windows ? $"rmdir \"{link}\"" : $"rm \"{link}\"");
            }
            _directoryLinks.Clear();
            Directory.Delete(_scratch, recursive: true);
        }

        private string Full(string path) => Path.Combine(_project, path);

        private void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            File.WriteAllText(Full(path), text);
        }

        internal static (int ExitCode, string Output) Shell(string command)
        {
            using var process = Process.Start(new ProcessStartInfo(
                s_windows ? "cmd.exe" : "/bin/sh",
                s_windows ? "/d /s /c \"" + command + "\"" : "-c '" + command + "'")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }

        // A junction on Windows, which needs no privilege; a symlink elsewhere.
        private void LinkDirectory(string path, string target)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            var made = Shell(s_windows
                ? $"mklink /J \"{Full(path)}\" \"{target}\""
                : $"ln -s \"{target}\" \"{Full(path)}\"");
            Assert.AreEqual(0, made.ExitCode, "the link could not be made");
            _directoryLinks.Add(Full(path));
        }

        private void LinkFile(string path, string target)
        {
            var made = Shell(s_windows
                ? $"mklink \"{Full(path)}\" \"{target}\""
                : $"ln -s \"{target}\" \"{Full(path)}\"");
            if (made.ExitCode != 0)
            {
                Assert.Ignore("NOT VERIFIED: this account may not create file symlinks.");
            }
        }

        private void AssertReads(string path, string canonicalPath, string text)
        {
            var read = _files.Read(path);
            Assert.IsTrue(read.Ok, path + ": " + Messages(read));
            Assert.AreEqual(new ChildWorkflowText(canonicalPath, text), read.Value, path);
        }

        private void AssertRefused(string path, string reason)
        {
            var read = _files.Read(path);
            Assert.IsFalse(read.Ok, path + " was read as " + read.Value?.CanonicalPath);
            Assert.AreEqual("OW-VAL-016 " + reason, Messages(read), path);
        }

        private static string Messages(Result<ChildWorkflowText> read) =>
            string.Join("; ", read.Diagnostics.Select(d => d.Code + " " + d.Message));

        // ── One file, one canonical path ─────────────────────────────────────

        [Test]
        public void EverySpellingOfAFile_HasOneCanonicalPath()
        {
            LinkDirectory("Assets/Linked", Full("Assets/Flows"));
            LinkDirectory("Packages/linked", Full("Assets/Flows"));

            AssertReads(Child, Child, "child");
            AssertReads("Assets/./Flows/./Child.opweave.json", Child, "child");
            AssertReads("Assets/Linked/Child.opweave.json", Child, "child");
            AssertReads("Packages/linked/Child.opweave.json", Child, "child");
        }

        // Windows ignores the case of a name and a trailing '.' or ' ', and knows
        // most files by a short name too.
        [Test]
        public void WindowsSpellingsOfAFile_HaveOneCanonicalPath()
        {
            RequireWindows();
            AssertReads("Assets/flows/CHILD.opweave.json", Child, "child");
            AssertReads("assets/FLOWS/child.OPWEAVE.JSON", Child, "child");
            AssertReads(@"Assets\Flows\Child.opweave.json", Child, "child");
            AssertReads("Assets./Flows /Child.opweave.json", Child, "child");
            AssertReads("Assets/Flows/Child.opweave.json.", Child, "child");
            AssertReads("Assets/Flows/Child.opweave.json::$DATA", Child, "child");
            var shortName = Path.GetFileName(
                Shell($"for %I in (\"{Full(Child)}\") do @echo %~sI").Output.Trim());
            AssertReads("Assets/Flows/" + shortName, Child, "child");
        }

        [Test]
        public void SymlinkToAFile_HasTheTargetsCanonicalPath()
        {
            LinkFile("Assets/Alias.opweave.json", Full(Child));

            AssertReads("Assets/Alias.opweave.json", Child, "child");
        }

        [Test]
        public void EmbeddedPackage_IsRead()
        {
            Write("Packages/com.example.flows/Child.opweave.json", "packaged");

            AssertReads(
                "Packages/com.example.flows/Child.opweave.json",
                "Packages/com.example.flows/Child.opweave.json", "packaged");
            AssertRefused("Packages/com.example.cached/Child.opweave.json", NotFound);
        }

        // ── Refused places ───────────────────────────────────────────────────

        [Test]
        public void FileOutsideTheProject_IsRefused()
        {
            var outside = Path.Combine(_scratch, "project-evil");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "Child.opweave.json"), "outside");
            LinkDirectory("Assets/Linked", outside);
            LinkDirectory("Packages/com.example.linked", outside);

            AssertRefused("Assets/Linked/Child.opweave.json", Outside);
            AssertRefused("Packages/com.example.linked/Child.opweave.json", Outside);
            AssertRefused("Assets/../../project-evil/Child.opweave.json", Outside);
        }

        [Test]
        public void SymlinkToAFileOutsideTheProject_IsRefused()
        {
            var outside = Path.Combine(_scratch, "Child.opweave.json");
            File.WriteAllText(outside, "outside");
            LinkFile("Assets/Alias.opweave.json", outside);

            AssertRefused("Assets/Alias.opweave.json", Outside);
        }

        [Test]
        public void ProjectFolderOtherThanAssetsAndPackages_IsRefused()
        {
            Write("Library/Child.opweave.json", "library");
            Write("AssetsOld/Child.opweave.json", "old");
            LinkDirectory("Assets/Linked", Full("Library"));

            AssertRefused("Assets/Linked/Child.opweave.json", NotAWorkflow);
            AssertRefused("Assets/../Library/Child.opweave.json", NotAWorkflow);
            AssertRefused("AssetsOld/Child.opweave.json", NotAWorkflow);
        }

        [Test]
        public void SymlinkToAnotherKindOfFile_IsRefused()
        {
            Write("Assets/Notes.txt", "notes");
            LinkFile("Assets/Notes.opweave.json", Full("Assets/Notes.txt"));

            AssertRefused("Assets/Notes.opweave.json", NotAWorkflow);
        }

        [Test]
        public void AlternateDataStream_IsRefused()
        {
            RequireWindows();
            Write("Assets/Notes.txt", "notes");
            var stream = Full("Assets/Notes.txt") + ":Hidden.opweave.json";
            Shell($"echo hidden> \"{stream}\"");
            Assert.AreEqual(
                "hidden", Shell($"more < \"{stream}\"").Output.Trim(),
                "the case needs a volume with data streams");

            Assert.IsFalse(_files.Read("Assets/Notes.txt:Hidden.opweave.json").Ok);
        }

        // Whether Windows takes such a name for a device depends on its version.
        [TestCase("Assets/NUL.opweave.json")]
        [TestCase("Assets/CON.opweave.json")]
        [TestCase("Assets/COM1.opweave.json")]
        [TestCase("Assets/AUX/Child.opweave.json")]
        [TestCase("Assets/NUL")]
        public void DeviceName_IsRefused(string path)
        {
            AssertRefused(path, NotFound);
        }

        // ── Files that cannot be read ────────────────────────────────────────

        [Test]
        public void FileThatCannotBeOpened_IsAFailureAndNeverAnException()
        {
            Directory.CreateDirectory(Full("Assets/Folder.opweave.json"));

            AssertRefused("Assets/Flows/Missing.opweave.json", NotFound);
            AssertRefused("Assets/Missing/Child.opweave.json", NotFound);
            AssertRefused("Assets/Folder.opweave.json", NotFound);
            AssertRefused(Child + "/Child.opweave.json", NotFound);
            AssertRefused("Assets/\0.opweave.json", NotFound);
            using (new FileStream(
                Full(Child), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                AssertRefused(Child, NotFound);
            }
            AssertReads(Child, Child, "child");
        }

        // The parent file is decoded by File.ReadAllText.
        [Test]
        public void Text_IsDecodedLikeTheParentFile()
        {
            const string text = "{\"title\":\"子ワークフロー\"}";
            foreach (var bytes in new[]
            {
                new UTF8Encoding(false).GetBytes(text),
                new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray(),
                Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray(),
                new byte[] { 0x7B, 0xFF, 0x7D },
            })
            {
                File.WriteAllBytes(Full(Child), bytes);
                AssertReads(Child, Child, File.ReadAllText(Full(Child)));
            }
        }

        private static void RequireWindows()
        {
            if (!s_windows)
            {
                Assert.Ignore("The case is about Windows file names.");
            }
        }
    }
}
