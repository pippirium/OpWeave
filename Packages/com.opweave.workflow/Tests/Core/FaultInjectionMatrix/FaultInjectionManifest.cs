#nullable enable

// T-W4.6-14 [Core]: the fault-injection coverage manifest model —
// fault-injection-matrix.json is the single machine-readable source for
// the SPEC §T.2 AT-F07 Operation x fault-point x restart-mode matrix.
// This loader parses and validates it so the Core suite can check schema,
// completeness and verdict/policy consistency mechanically; the Editor
// suite re-reads the same file against the live Operation registry.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpWeave.Core;

namespace OpWeave.Core.Tests
{
    /// <summary>One manifest cell: the expected verdict for an
    /// Operation at a fault point under a restart mode.</summary>
    internal sealed class MatrixCell
    {
        internal string Verdict = "";
        internal string Status = "executed";
        internal string? Harness;
        internal string? Reason;
    }

    /// <summary>One manifest row: an Operation and its full cell grid.</summary>
    internal sealed class MatrixOperation
    {
        internal string Id = "";
        internal string Idempotency = "";
        internal string ExecutionMode = "";
        internal bool Mutation;
        internal string? ExclusionReason;
        // fault point -> restart mode -> cell
        internal readonly Dictionary<string, Dictionary<string, MatrixCell>> Cells =
            new Dictionary<string, Dictionary<string, MatrixCell>>();
    }

    internal sealed class FaultInjectionManifest
    {
        internal int FormatVersion;
        internal string Ticket = "";
        internal readonly List<string> FaultPoints = new List<string>();
        internal readonly List<string> RestartModes = new List<string>();
        internal readonly HashSet<string> Verdicts = new HashSet<string>(
            StringComparer.Ordinal);
        internal readonly List<MatrixOperation> Operations =
            new List<MatrixOperation>();

        internal static readonly string[] BoundaryFaultPoints =
        {
            "preflight", "journal-append", "pre-mutation",
            "post-mutation", "outcome-publish", "cache-write",
        };

        // A mechanism fault maps to exactly one restart mode — the
        // injection itself is the session boundary.
        internal static readonly IReadOnlyDictionary<string, string>
            MechanismFaultModes = new Dictionary<string, string>
            {
                ["domain-reload"] = "same-session",
                ["process-kill"] = "process",
            };

        /// <summary>The path of fault-injection-matrix.json, found by
        /// walking ancestors from the test assembly directory — the same
        /// search works under dotnet (bin/Debug/net8.0) and EditMode
        /// (TestProject/Library/ScriptAssemblies).</summary>
        internal static string ManifestPath()
        {
            var probe = new DirectoryInfo(
                Path.GetDirectoryName(
                    typeof(FaultInjectionManifest).Assembly.Location)!);
            while (probe is not null)
            {
                var candidate = Path.Combine(
                    probe.FullName, "Packages", "com.opweave.workflow",
                    "Tests", "Core", "FaultInjectionMatrix",
                    "fault-injection-matrix.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                probe = probe.Parent;
            }
            throw new FileNotFoundException(
                "fault-injection-matrix.json not found above " +
                typeof(FaultInjectionManifest).Assembly.Location);
        }

        internal static FaultInjectionManifest Load(string? path = null)
        {
            var doc = JObject.Parse(File.ReadAllText(path ?? ManifestPath()));
            var m = new FaultInjectionManifest
            {
                FormatVersion = (int)(doc["formatVersion"] ??
                    throw new InvalidDataException("missing formatVersion")),
                Ticket = (string?)doc["id"] ?? "",
            };
            foreach (var p in (JObject)doc["faultPoints"]!)
            {
                m.FaultPoints.Add(p.Key);
            }
            foreach (var p in (JObject)doc["restartModes"]!)
            {
                m.RestartModes.Add(p.Key);
            }
            foreach (var p in (JObject)doc["verdicts"]!)
            {
                m.Verdicts.Add(p.Key);
            }
            foreach (var item in (JArray)doc["operations"]!)
            {
                m.Operations.Add(ParseOperation((JObject)item));
            }
            foreach (var item in (JArray)doc["excluded"]!)
            {
                var op = (JObject)item;
                m.Operations.Add(new MatrixOperation
                {
                    Id = (string)op["id"]!,
                    Idempotency = (string)op["idempotency"]!,
                    ExecutionMode = (string)op["executionMode"]!,
                    Mutation = false,
                    ExclusionReason = (string?)op["reason"] ?? "",
                });
            }
            return m;
        }

        private static MatrixOperation ParseOperation(JObject op)
        {
            var row = new MatrixOperation
            {
                Id = (string)op["id"]!,
                Idempotency = (string)op["idempotency"]!,
                ExecutionMode = (string)op["executionMode"]!,
                Mutation = (bool)op["mutation"]!,
            };
            var cells = (JObject)op["cells"]!;
            foreach (var fault in cells.Properties())
            {
                var modes = new Dictionary<string, MatrixCell>();
                foreach (var mode in ((JObject)fault.Value).Properties())
                {
                    modes[mode.Name] = ParseCell(mode.Value);
                }
                row.Cells[fault.Name] = modes;
            }
            return row;
        }

        private static MatrixCell ParseCell(JToken value)
        {
            if (value is JValue v)
            {
                return new MatrixCell { Verdict = (string)v.Value! };
            }
            var o = (JObject)value;
            return new MatrixCell
            {
                Verdict = (string)o["v"]!,
                Harness = (string?)o["h"],
                Status = (string?)o["s"] ?? "executed",
                Reason = (string?)o["r"],
            };
        }

        /// <summary>Every (mutation Operation x fault point x restart
        /// mode) combination the manifest must carry — boundary faults
        /// under all three modes, mechanism faults under their implied
        /// mode only.</summary>
        internal IEnumerable<(MatrixOperation op, string fault, string mode,
            MatrixCell cell)> Cells()
        {
            foreach (var op in Operations.Where(o => o.Mutation))
            {
                foreach (var fault in BoundaryFaultPoints)
                {
                    foreach (var mode in RestartModes)
                    {
                        if (op.Cells.TryGetValue(fault, out var modes) &&
                            modes.TryGetValue(mode, out var cell))
                        {
                            yield return (op, fault, mode, cell);
                        }
                        else
                        {
                            yield return (op, fault, mode,
                                new MatrixCell { Status = "missing" });
                        }
                    }
                }
                foreach (var mech in MechanismFaultModes)
                {
                    if (op.Cells.TryGetValue(mech.Key, out var modes) &&
                        modes.TryGetValue(mech.Value, out var cell))
                    {
                        yield return (op, mech.Key, mech.Value, cell);
                    }
                    else
                    {
                        yield return (op, mech.Key, mech.Value,
                            new MatrixCell { Status = "missing" });
                    }
                }
            }
        }
    }
}
