#nullable enable

using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class ExternalLifecycleMatrixHarnessTests
    {
        [Test]
        public void MatrixDefinition_HasTwentyUniqueRowsAndNoPassClassification()
        {
            var rows = ExternalLifecycleEvidence.MatrixRowsJson()
                .Cast<JObject>()
                .ToArray();

            Assert.That(rows, Has.Length.EqualTo(20),
                "the external lifecycle matrix definition must stay explicit");
            Assert.That(rows.Select(row => row["id"]?.ToString()).ToArray(),
                Is.Unique,
                "matrix row IDs must be unique");
            Assert.That(rows.Select(row => row["name"]?.ToString()).ToArray(),
                Is.Unique,
                "matrix row names must be unique");
            foreach (var row in rows)
            {
                Assert.That(row["id"]?.ToString(), Does.Match("^EXT-LC-[0-9]{2}$"));
                Assert.That(row["name"]?.ToString(), Is.Not.Null.And.Not.Empty);
                Assert.That(row["requiredEvidence"]?.ToString(),
                    Is.Not.Null.And.Not.Empty);
                Assert.That(row["classification"]?.ToString(),
                    Is.EqualTo("repository-prepared evidence only; not a PASS verdict"),
                    "a repository-side matrix definition is evidence preparation, never a pass");
            }

            var definition = ExternalLifecycleEvidence.MatrixDefinitionJson();
            Assert.That(definition["ticketId"]?.ToString(),
                Is.EqualTo(ExternalLifecycleEvidence.TicketId));
            Assert.That(definition["acceptanceId"]?.ToString(),
                Is.EqualTo(ExternalLifecycleEvidence.AcceptanceId));
            Assert.That(definition["revisionA"]?.ToString(),
                Is.EqualTo("92865779755002c4b928a2d788d55dceddc99c86"));
            Assert.That(definition["revisionB"]?.ToString(),
                Is.EqualTo("c1ec78ebd4eefafb1621eaa15f7d88152509fc23"));
            Assert.That(definition["requiredEditors"]!
                .Values<string>()
                .ToArray(),
                Is.EqualTo(new[] { "6000.5.11f1", "6000.0.67f1" }));
        }

        [Test]
        public void ArtifactSessionLayout_StaysInsideTestProjectLibrary()
        {
            var evidenceRoot = Path.GetFullPath(ExternalLifecycleEvidence.EvidenceRoot);
            var sessionRoot = Path.GetFullPath(ExternalLifecycleEvidence.SessionRoot);
            var relative = ExternalLifecycleEvidence.ProjectRelative(sessionRoot);

            Assert.That(relative.Replace('\\', '/'),
                Does.StartWith("Library/OpWeaveExternalLifecycleMatrix/"));
            Assert.That(sessionRoot, Does.StartWith(evidenceRoot),
                "matrix evidence must stay inside the project's Library tree");
            Assert.That(relative.Replace('\\', '/'),
                Does.Not.StartWith("Packages/"),
                "matrix evidence must never masquerade as a package-source change");
            var sessionSegments = sessionRoot.Substring(evidenceRoot.Length)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Where(segment => segment.Length != 0);
            foreach (var segment in sessionSegments)
            {
                Assert.That(segment, Has.Length.LessThanOrEqualTo(
                    ExternalLifecycleEvidence.MaxPathSegmentLength),
                    "evidence path segments must stay bounded on deep Windows roots");
            }
        }

        [Test]
        public void EditorIdentity_CarriesExactVersionAndExecutableEvidenceSlots()
        {
            var identity = ExternalLifecycleEvidence.EditorIdentity();

            Assert.That(identity["unityVersion"]?.ToString(),
                Is.Not.Null.And.Not.Empty);
            Assert.That(identity.ContainsKey("productVersion"), Is.True,
                "the exact product-version slot must exist even when the host cannot fill it");
            Assert.That(identity.ContainsKey("fileVersion"), Is.True);
            Assert.That(identity["applicationPath"]?.ToString(),
                Is.Not.Null.And.Not.Empty);
            Assert.That(identity["operatingSystem"]?.ToString(),
                Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public void GeneratedFileNames_AreBoundedDeterministicAndCollisionResistant()
        {
            var utc = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
            var sharedPrefix = "sample-" + new string('r', 120);
            var firstSource = sharedPrefix + "-first.json";
            var secondSource = sharedPrefix + "-second.json";

            var first = ExternalLifecycleEvidence.CreateArtifactFileName(
                "run-status", firstSource, utc, "0123456789ab");
            var repeat = ExternalLifecycleEvidence.CreateArtifactFileName(
                "run-status", firstSource, utc, "0123456789ab");
            var second = ExternalLifecycleEvidence.CreateArtifactFileName(
                "run-status", secondSource, utc, "0123456789ab");
            var otherToken = ExternalLifecycleEvidence.CreateArtifactFileName(
                "run-status", firstSource, utc, "ba9876543210");

            Assert.That(first, Is.EqualTo(repeat),
                "the stable hash suffix must make truncation deterministic");
            Assert.That(first, Has.Length.LessThanOrEqualTo(
                ExternalLifecycleEvidence.MaxGeneratedFileNameLength));
            Assert.That(second, Has.Length.LessThanOrEqualTo(
                ExternalLifecycleEvidence.MaxGeneratedFileNameLength));
            Assert.That(first, Is.Not.EqualTo(second),
                "inputs sharing every retained character must still differ by hash");
            Assert.That(first, Is.Not.EqualTo(otherToken),
                "same-directory unique tokens must remain part of the final name");
            Assert.That(first, Does.Match("^[A-Za-z0-9._-]+$"));
            Assert.That(first, Does.EndWith(".json"));

            var row = ExternalLifecycleEvidence.CreateRowFileName(
                ExternalLifecycleMatrixRows.ExecuteSamplesSuccessContract,
                new string('p', 120), utc, "0123456789ab");
            Assert.That(row, Has.Length.LessThanOrEqualTo(
                ExternalLifecycleEvidence.MaxGeneratedFileNameLength));

            var temporaryFirst = ExternalLifecycleEvidence.TemporaryFileName(
                firstSource, "0123456789abcdef");
            var temporarySecond = ExternalLifecycleEvidence.TemporaryFileName(
                secondSource, "0123456789abcdef");
            Assert.That(temporaryFirst, Has.Length.LessThanOrEqualTo(42));
            Assert.That(temporaryFirst, Is.Not.EqualTo(temporarySecond),
                "temporary names must not reintroduce the long-path collision");
        }
    }
}
