#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal static class ExternalLifecycleMatrixRows
    {
        internal const string InstallGitUpmProvenance = "EXT-LC-01";
        internal const string InstallCompileDomainReload = "EXT-LC-02";
        internal const string RegisterAtomicSnapshot = "EXT-LC-03";
        internal const string RegisterRegistryProvenance = "EXT-LC-04";
        internal const string RegisterCompiledAssemblyFingerprint = "EXT-LC-05";
        internal const string RegisterDiffAdded = "EXT-LC-06";
        internal const string ValidateSamplesStatic = "EXT-LC-07";
        internal const string ExecuteSamplesSuccessContract = "EXT-LC-08";
        internal const string FingerprintRevisionABaseline = "EXT-LC-09";
        internal const string FingerprintRevisionBProvenance = "EXT-LC-10";
        internal const string FingerprintCompiledImplementationChanged = "EXT-LC-11";
        internal const string FingerprintDiffImplementationChanged = "EXT-LC-12";
        internal const string FingerprintStalePlanHashRejected = "EXT-LC-13";
        internal const string ValuesNullVsMissing = "EXT-LC-14";
        internal const string PlanFileDigest = "EXT-LC-15";
        internal const string RemoveUpmRemoveReload = "EXT-LC-16";
        internal const string RemoveNoStaleRegistryDiff = "EXT-LC-17";
        internal const string RemoveDependentValidationError = "EXT-LC-18";
        internal const string RemoveReinstallSameSha = "EXT-LC-19";
        internal const string PackageOpWeaveTreeImmutable = "EXT-LC-20";
    }

    internal static class ExternalLifecycleEvidence
    {
        internal const string TicketId = "T-W2.13-03";
        internal const string AcceptanceId =
            "local:T-W2.13-03:external-lifecycle-matrix";

        private const string SessionRootKey =
            "OpWeave.ExternalLifecycleMatrix.SessionRoot";
        private const string EvidenceSchemaVersion =
            "opweave.external-lifecycle-evidence/1";
        private const string MatrixSchemaVersion =
            "opweave.external-lifecycle-matrix/1";
        private const string EvidenceClassification =
            "repository-prepared evidence only; not a PASS verdict";
        internal const int MaxGeneratedFileNameLength = 80;
        internal const int MaxPathSegmentLength = 48;
        private const int ArtifactKindSegmentLength = 24;
        private const int TemporaryNameSegmentLength = 20;
        private const int UniqueTokenLength = 12;
        private const int TemporaryTokenLength = 16;
        private const int HashSuffixLength = 12;

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        private static readonly (string Id, string Name, string Evidence)[] s_rows =
        {
            (ExternalLifecycleMatrixRows.InstallGitUpmProvenance,
                "install.git-upm-provenance",
                "real Client.Add success, independent Git URL and pinned SHA, packages-lock copy and PackageInfo provenance"),
            (ExternalLifecycleMatrixRows.InstallCompileDomainReload,
                "install.compile-domain-reload",
                "compile/import settle evidence and the install domain-reload boundary"),
            (ExternalLifecycleMatrixRows.RegisterAtomicSnapshot,
                "register.atomic-snapshot",
                "one published Registry snapshot containing the Operation, TypeProvider, custom type and Codec"),
            (ExternalLifecycleMatrixRows.RegisterRegistryProvenance,
                "register.registry-provenance",
                "RegisteredOperation package ID, defining assembly, pinned resolved commit and registry fingerprint fields"),
            (ExternalLifecycleMatrixRows.RegisterCompiledAssemblyFingerprint,
                "register.compiled-assembly-fingerprint",
                "compiled defining-assembly path/SHA-256 compared with the Registry implementationHash"),
            (ExternalLifecycleMatrixRows.RegisterDiffAdded,
                "register.diff-added",
                "persisted Registry diff evidence for the sample Operation addition"),
            (ExternalLifecycleMatrixRows.ValidateSamplesStatic,
                "validate.samples-static",
                "every shipped Samples~ workflow validated through validate_workflow with planHash and step count"),
            (ExternalLifecycleMatrixRows.ExecuteSamplesSuccessContract,
                "execute.samples-success-contract",
                "every shipped Samples~ workflow executed through execute_workflow/get_run_status with outputs and change journal evidence"),
            (ExternalLifecycleMatrixRows.FingerprintRevisionABaseline,
                "fingerprint.revision-a-baseline",
                "revision-A compiled implementation fingerprint and planHash baseline"),
            (ExternalLifecycleMatrixRows.FingerprintRevisionBProvenance,
                "fingerprint.revision-b-provenance",
                "revision-B packages-lock, PackageInfo and Registry provenance"),
            (ExternalLifecycleMatrixRows.FingerprintCompiledImplementationChanged,
                "fingerprint.compiled-implementation-changed",
                "identical descriptor hash with changed compiled implementation hash across revisions A and B"),
            (ExternalLifecycleMatrixRows.FingerprintDiffImplementationChanged,
                "fingerprint.diff-implementation-changed",
                "persisted implementationChanged Registry diff for the identical Operation identity"),
            (ExternalLifecycleMatrixRows.FingerprintStalePlanHashRejected,
                "fingerprint.stale-planhash-rejected",
                "post-change planHash differs and execute_workflow rejects the pre-change planHash with OW-RUN-003"),
            (ExternalLifecycleMatrixRows.ValuesNullVsMissing,
                "values.null-vs-missing",
                "resolvedWorkflow explicit-null/Missing distinction and distinct planHash values"),
            (ExternalLifecycleMatrixRows.PlanFileDigest,
                "plan.planfiledigest",
                "persisted plan.json bytes, SHA-256, RunAccepted planFileDigest and successful RunStore.Load"),
            (ExternalLifecycleMatrixRows.RemoveUpmRemoveReload,
                "remove.upm-remove-reload",
                "real Client.Remove success, package absence and removal domain-reload boundary"),
            (ExternalLifecycleMatrixRows.RemoveNoStaleRegistryDiff,
                "remove.no-stale-registry-diff",
                "post-removal Registry snapshot without stale Operation/type/provider entries and persisted removed diff"),
            (ExternalLifecycleMatrixRows.RemoveDependentValidationError,
                "remove.dependent-validation-error",
                "dependent workflow validation rejection with OW-OP-001 after removal"),
            (ExternalLifecycleMatrixRows.RemoveReinstallSameSha,
                "remove.reinstall-same-sha",
                "same pinned SHA reinstall provenance and registration evidence"),
            (ExternalLifecycleMatrixRows.PackageOpWeaveTreeImmutable,
                "package.opweave-tree-immutable",
                "before/after SHA-256 tree digest for Packages/com.opweave.workflow"),
        };

        internal static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        internal static string EvidenceRoot =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveExternalLifecycleMatrix");

        internal static string SessionRoot
        {
            get
            {
                var existing = SessionState.GetString(SessionRootKey, "");
                if (existing.Length != 0)
                {
                    return existing;
                }
                var stamp =
                    DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'") +
                    "-p" + Process.GetCurrentProcess().Id.ToString() +
                    "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var root = Path.Combine(
                    EvidenceRoot,
                    BoundedSegment(Application.unityVersion, MaxPathSegmentLength),
                    BoundedSegment(stamp, MaxPathSegmentLength));
                SessionState.SetString(SessionRootKey, root);
                return root;
            }
        }

        private static string RowsDirectory => Path.Combine(SessionRoot, "rows");
        private static string ArtifactsDirectory => Path.Combine(SessionRoot, "artifacts");
        private static string MatrixDefinitionPath =>
            Path.Combine(SessionRoot, "matrix-definition.json");
        private static string EvidenceIndexPath =>
            Path.Combine(SessionRoot, "matrix-evidence.ndjson");

        internal static JArray MatrixRowsJson()
        {
            var rows = new JArray();
            foreach (var row in s_rows)
            {
                rows.Add(new JObject
                {
                    ["id"] = row.Id,
                    ["name"] = row.Name,
                    ["requiredEvidence"] = row.Evidence,
                    ["classification"] = EvidenceClassification,
                });
            }
            return rows;
        }

        internal static JObject MatrixDefinitionJson() =>
            new JObject
            {
                ["schemaVersion"] = MatrixSchemaVersion,
                ["ticketId"] = TicketId,
                ["acceptanceId"] = AcceptanceId,
                ["sampleRepository"] =
                    "https://github.com/pippirium/OpWeave-Sample-Operations.git",
                ["revisionA"] = "92865779755002c4b928a2d788d55dceddc99c86",
                ["revisionB"] = "c1ec78ebd4eefafb1621eaa15f7d88152509fc23",
                ["requiredEditors"] = new JArray("6000.5.11f1", "6000.0.67f1"),
                ["classification"] = EvidenceClassification,
                ["rows"] = MatrixRowsJson(),
            };

        internal static JObject EditorIdentity()
        {
            string? productVersion = null;
            string? fileVersion = null;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(
                    EditorApplication.applicationPath);
                productVersion = info.ProductVersion;
                fileVersion = info.FileVersion;
            }
            catch (Exception)
            {
                // The version string below remains the minimum identity; a
                // missing product-version field is evidence, not something to invent.
            }
            return new JObject
            {
                ["unityVersion"] = Application.unityVersion,
                ["applicationPath"] = EditorApplication.applicationPath,
                ["productVersion"] = productVersion,
                ["fileVersion"] = fileVersion,
                ["operatingSystem"] = SystemInfo.operatingSystem,
                ["processId"] = Process.GetCurrentProcess().Id,
            };
        }

        internal static void Record(string rowId, string phase, JObject evidence)
        {
            if (!s_rows.Any(row => row.Id == rowId))
            {
                throw new ArgumentException(
                    "Unknown external lifecycle matrix row: " + rowId, nameof(rowId));
            }
            if (evidence is null)
            {
                throw new ArgumentNullException(nameof(evidence));
            }
            EnsureMatrixDefinition();
            var row = s_rows.First(candidate => candidate.Id == rowId);
            var now = DateTime.UtcNow;
            var envelope = new JObject
            {
                ["schemaVersion"] = EvidenceSchemaVersion,
                ["ticketId"] = TicketId,
                ["acceptanceId"] = AcceptanceId,
                ["classification"] = EvidenceClassification,
                ["row"] = new JObject
                {
                    ["id"] = row.Id,
                    ["name"] = row.Name,
                    ["requiredEvidence"] = row.Evidence,
                },
                ["phase"] = phase,
                ["test"] = TestContext.CurrentContext.Test.FullName,
                ["utc"] = now.ToString("O"),
                ["editor"] = EditorIdentity(),
                ["evidence"] = evidence,
            };
            Directory.CreateDirectory(RowsDirectory);
            var fileName = CreateRowFileName(
                rowId, phase, now, NewUniqueToken(UniqueTokenLength));
            AtomicWrite(
                Path.Combine(RowsDirectory, fileName),
                s_utf8.GetBytes(envelope.ToString(Newtonsoft.Json.Formatting.Indented)));
            Directory.CreateDirectory(SessionRoot);
            File.AppendAllText(
                EvidenceIndexPath,
                envelope.ToString(Newtonsoft.Json.Formatting.None) + "\n",
                s_utf8);
        }

        internal static string WriteTextArtifact(
            string kind, string fileName, string content) =>
            WriteBytesArtifact(kind, fileName, s_utf8.GetBytes(content));

        internal static string WriteBytesArtifact(
            string kind, string fileName, byte[] content)
        {
            Directory.CreateDirectory(ArtifactsDirectory);
            var safeName = CreateArtifactFileName(
                kind, fileName, DateTime.UtcNow, NewUniqueToken(UniqueTokenLength));
            var path = Path.Combine(ArtifactsDirectory, safeName);
            AtomicWrite(path, content);
            return ProjectRelative(path);
        }

        internal static string CreateRowFileName(
            string rowId, string phase, DateTime utc, string uniqueToken)
        {
            var prefix = BoundedSegment(rowId, 16) + "--";
            var token = BoundedSegment(uniqueToken, UniqueTokenLength);
            var suffix =
                "--" + Timestamp(utc) + "-" + token + ".json";
            var phaseLength = Math.Min(
                MaxPathSegmentLength,
                MaxGeneratedFileNameLength - prefix.Length - suffix.Length);
            return prefix + BoundedSegment(phase, phaseLength) + suffix;
        }

        internal static string CreateArtifactFileName(
            string kind, string fileName, DateTime utc, string uniqueToken)
        {
            var safeKind = BoundedSegment(kind, ArtifactKindSegmentLength);
            var token = BoundedSegment(uniqueToken, UniqueTokenLength);
            var prefix =
                Timestamp(utc) + "-" + token + "-" +
                safeKind + "-";
            var fileNameLength =
                MaxGeneratedFileNameLength - prefix.Length;
            return prefix + BoundedFileNameSegment(fileName, fileNameLength);
        }

        internal static string TemporaryFileName(
            string finalFileName, string uniqueToken) =>
            ".owt-" + BoundedSegment(uniqueToken, TemporaryTokenLength) + "-" +
            BoundedFileNameSegment(finalFileName, TemporaryNameSegmentLength);

        internal static JObject CapturePackagesLock()
        {
            var path = Path.Combine(ProjectRoot, "Packages", "packages-lock.json");
            if (!File.Exists(path))
            {
                return new JObject
                {
                    ["present"] = false,
                    ["path"] = ProjectRelative(path),
                };
            }
            var bytes = File.ReadAllBytes(path);
            return new JObject
            {
                ["present"] = true,
                ["path"] = ProjectRelative(path),
                ["sha256"] = Sha256Hex(bytes),
                ["byteLength"] = bytes.Length,
                ["artifactPath"] = WriteBytesArtifact(
                    "packages-lock", "packages-lock.json", bytes),
            };
        }

        internal static JObject PackageInfoEvidence(string packageId)
        {
            UnityEditor.PackageManager.PackageInfo? info = null;
            try
            {
                info = UnityEditor.PackageManager.PackageInfo.FindForPackageName(packageId);
            }
            catch (Exception)
            {
                // Absence is represented in the evidence; the lifecycle test owns the assertion.
            }
            if (info is null)
            {
                return new JObject
                {
                    ["present"] = false,
                    ["packageId"] = packageId,
                };
            }
            return new JObject
            {
                ["present"] = true,
                ["name"] = info.name,
                ["packageId"] = info.packageId,
                ["version"] = info.version,
                ["source"] = info.source.ToString(),
                ["resolvedPath"] = info.resolvedPath,
                ["gitHash"] = info.git?.hash,
                ["gitRevision"] = info.git?.revision,
            };
        }

        internal static JObject RegisteredOperationEvidence(RegisteredOperation operation) =>
            new JObject
            {
                ["id"] = operation.Descriptor.Id,
                ["version"] = operation.Descriptor.Version,
                ["origin"] = operation.Origin.ToString(),
                ["assemblyName"] = operation.AssemblyName,
                ["sourceFile"] = operation.SourceFile,
                ["packageId"] = operation.PackageId,
                ["resolvedCommit"] = operation.ResolvedCommit,
                ["descriptorHash"] = operation.DescriptorHash,
                ["implementationHash"] = operation.ImplementationHash,
                ["inputs"] = new JArray(operation.Descriptor.Inputs.Select(port =>
                    new JObject
                    {
                        ["name"] = port.Name,
                        ["type"] = port.Type,
                        ["required"] = port.Required,
                    })),
                ["outputs"] = new JArray(operation.Descriptor.Outputs.Select(port =>
                    new JObject
                    {
                        ["name"] = port.Name,
                        ["type"] = port.Type,
                        ["required"] = port.Required,
                    })),
            };

        internal static JObject CompiledAssemblyEvidence(
            string assemblyName, string implementationHash)
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(candidate => candidate.GetName().Name == assemblyName);
            var location = "";
            if (assembly is not null)
            {
                try
                {
                    location = assembly.Location ?? "";
                }
                catch (Exception)
                {
                    location = "";
                }
            }
            var exists = location.Length != 0 && File.Exists(location);
            var bytes = exists ? File.ReadAllBytes(location) : Array.Empty<byte>();
            var sha256 = exists ? Sha256Hex(bytes) : null;
            return new JObject
            {
                ["assemblyLoaded"] = assembly is not null,
                ["assemblyName"] = assemblyName,
                ["compiledAssemblyPath"] = location,
                ["compiledAssemblyExists"] = exists,
                ["compiledAssemblySha256"] = sha256,
                ["compiledAssemblyByteLength"] = exists ? bytes.Length : 0,
                ["registryImplementationHash"] = implementationHash,
                ["matchesImplementationHash"] =
                    sha256 is not null &&
                    string.Equals(sha256, implementationHash, StringComparison.Ordinal),
            };
        }

        internal static JObject RegistrySnapshotEvidence(RegistrySnapshot snapshot)
        {
            var operations = new JArray();
            foreach (var operation in snapshot.Operations)
            {
                operations.Add(RegisteredOperationEvidence(operation));
            }
            var types = new JArray();
            foreach (var type in snapshot.Types.All)
            {
                types.Add(new JObject
                {
                    ["id"] = type.Id,
                    ["kind"] = type.Kind.ToString(),
                    ["genericArity"] = type.GenericArity,
                    ["baseTypes"] = new JArray(type.BaseTypes),
                    ["codecType"] = type.Codec?.GetType().FullName,
                    ["codecAssembly"] = type.Codec?.GetType().Assembly.GetName().Name,
                });
            }
            return new JObject
            {
                ["generationId"] = snapshot.GenerationId,
                ["registryHash"] = snapshot.RegistryHash,
                ["operationCount"] = snapshot.Operations.Count,
                ["typeCount"] = snapshot.Types.All.Count,
                ["operations"] = operations,
                ["types"] = types,
                ["failures"] = RegistryChangesJson(snapshot.Failures),
                ["typeFailures"] = new JArray(snapshot.TypeFailures.Select(failure =>
                    new JObject
                    {
                        ["kind"] = failure.Kind.ToString(),
                        ["typeId"] = failure.TypeId,
                        ["providerId"] = failure.ProviderId,
                        ["assemblyName"] = failure.AssemblyName,
                        ["detail"] = failure.Detail,
                    })),
            };
        }

        internal static JObject RegistryDiffEvidence(RegistryDiffResult diff) =>
            new JObject
            {
                ["previousSnapshot"] = diff.PreviousSnapshot,
                ["unavailableReason"] = diff.UnavailableReason,
                ["persistenceError"] = diff.PersistenceError,
                ["changesRecorded"] = diff.ChangesRecorded,
                ["previous"] = diff.Previous is null
                    ? null
                    : new JObject
                    {
                        ["generationId"] = diff.Previous.GenerationId,
                        ["registryHash"] = diff.Previous.RegistryHash,
                        ["operationCount"] = diff.Previous.Operations.Count,
                    },
                ["current"] = new JObject
                {
                    ["generationId"] = diff.Current.GenerationId,
                    ["registryHash"] = diff.Current.RegistryHash,
                    ["operationCount"] = diff.Current.Operations.Count,
                },
                ["changes"] = RegistryChangesJson(diff.Changes),
            };

        internal static JArray RegistryChangesJson(IEnumerable<RegistryChange> changes) =>
            new JArray(changes.Select(change => new JObject
            {
                ["kind"] = change.Kind,
                ["operationId"] = change.OperationId,
                ["version"] = change.Version,
                ["sourceFile"] = change.SourceFile,
                ["diagnostics"] = DiagnosticsJson(change.Diagnostics),
            }));

        internal static JArray DiagnosticsJson(IEnumerable<Diagnostic> diagnostics) =>
            new JArray(diagnostics.Select(diagnostic => new JObject
            {
                ["code"] = diagnostic.Code,
                ["severity"] = diagnostic.Severity.ToString(),
                ["message"] = diagnostic.Message,
                ["nodeId"] = diagnostic.NodeId,
                ["port"] = diagnostic.Port,
                ["jsonPath"] = diagnostic.JsonPath,
                ["hint"] = diagnostic.Hint,
                ["retryable"] = diagnostic.Retryable,
            }));

        internal static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(bytes);
                var text = new StringBuilder(hash.Length * 2);
                foreach (var value in hash)
                {
                    text.Append(value.ToString("x2"));
                }
                return text.ToString();
            }
        }

        internal static string ProjectRelative(string path)
        {
            var full = Path.GetFullPath(path);
            var root = ProjectRoot.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? full.Substring(root.Length).Replace('\\', '/')
                : full;
        }

        private static void EnsureMatrixDefinition()
        {
            if (File.Exists(MatrixDefinitionPath))
            {
                return;
            }
            Directory.CreateDirectory(SessionRoot);
            AtomicWrite(
                MatrixDefinitionPath,
                s_utf8.GetBytes(MatrixDefinitionJson().ToString(
                    Newtonsoft.Json.Formatting.Indented)));
        }

        private static void AtomicWrite(string path, byte[] content)
        {
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (directory is null)
            {
                throw new IOException(
                    "The evidence path has no containing directory: " + fullPath);
            }
            Directory.CreateDirectory(directory);
            string? temporary = null;
            var temporaryCreated = false;
            try
            {
                temporary = Path.Combine(
                    directory,
                    TemporaryFileName(
                        Path.GetFileName(fullPath),
                        NewUniqueToken(TemporaryTokenLength)));
                using (var stream = new FileStream(
                    temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    temporaryCreated = true;
                    stream.Write(content, 0, content.Length);
                    stream.Flush(true);
                }
                DurableRename.Move(temporary, fullPath);
                temporary = null;
            }
            finally
            {
                if (temporaryCreated && temporary is not null && File.Exists(temporary))
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        private static string Timestamp(DateTime utc) =>
            utc.ToString("yyyyMMddHHmmssfff");

        private static string NewUniqueToken(int length) =>
            Guid.NewGuid().ToString("N").Substring(0, length);

        private static string BoundedSegment(string value, int maxLength)
        {
            var sanitized = Sanitize(value);
            if (sanitized.Length == 0)
            {
                sanitized = "unnamed";
            }
            if (sanitized.Length <= maxLength)
            {
                return sanitized;
            }
            var hash = StableShortHash(value);
            var prefixLength = maxLength - hash.Length - 1;
            if (prefixLength < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxLength), maxLength,
                    "The bounded evidence segment must fit its hash suffix.");
            }
            return sanitized.Substring(0, prefixLength) + "-" + hash;
        }

        private static string BoundedFileNameSegment(string value, int maxLength)
        {
            var original = FileNameOnly(value);
            var sanitized = Sanitize(original);
            if (sanitized.Length == 0)
            {
                sanitized = "artifact";
            }
            if (sanitized.Length <= maxLength)
            {
                return sanitized;
            }

            var extension = Path.GetExtension(sanitized);
            if (extension.Length > HashSuffixLength)
            {
                extension = "";
            }
            var stem = extension.Length == 0
                ? sanitized
                : sanitized.Substring(0, sanitized.Length - extension.Length);
            var hash = StableShortHash(original);
            var prefixLength =
                maxLength - extension.Length - hash.Length - 1;
            if (prefixLength < 1)
            {
                extension = "";
                stem = sanitized;
                prefixLength = maxLength - hash.Length - 1;
            }
            if (prefixLength < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxLength), maxLength,
                    "The bounded evidence file name must fit its hash suffix.");
            }
            return stem.Substring(0, prefixLength) + "-" + hash + extension;
        }

        private static string StableShortHash(string value) =>
            Sha256Hex(s_utf8.GetBytes(value)).Substring(0, HashSuffixLength);

        private static string FileNameOnly(string value)
        {
            var normalized = value.Replace('\\', '/');
            var separator = normalized.LastIndexOf('/');
            return separator < 0 ? normalized : normalized.Substring(separator + 1);
        }

        private static string Sanitize(string value)
        {
            var chars = value.Select(character =>
                char.IsLetterOrDigit(character) || character == '.' || character == '-' || character == '_'
                    ? character
                    : '-').ToArray();
            return new string(chars);
        }
    }
}
