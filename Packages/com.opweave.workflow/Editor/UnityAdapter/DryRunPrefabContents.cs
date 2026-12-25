#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Runtime;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// The prefab contents (SPEC §G6) that would be open when a Dry Run reaches
    /// one step, worked out from the <c>unity.prefab.open_contents</c> and
    /// <c>unity.prefab.save_contents</c> steps before it. Nothing is loaded:
    /// SPEC §D8 item 1 executes no step, so there is no editing root to find.
    /// </summary>
    /// <remarks>
    /// Which Prefab a step opens or saves is not always known — its port may be
    /// a pending value. An unknown is never a reason to refuse a later step: the
    /// Run itself still judges it.
    /// </remarks>
    internal sealed class DryRunPrefabContents
    {
        private readonly List<Session> _open = new List<Session>();
        private readonly RefResolver _refs;

        internal DryRunPrefabContents(
            IReadOnlyList<DryRunStepRequest> precedingSteps, RefResolver refs)
        {
            _refs = refs;
            foreach (var step in precedingSteps)
            {
                if (step.OperationId == PermissionValidationPhase.PrefabOpenContentsOperation)
                {
                    _open.Add(Opened(step));
                }
                else if (step.OperationId ==
                    PermissionValidationPhase.PrefabSaveContentsOperation)
                {
                    Close(step);
                }
            }
        }

        /// <summary>
        /// The sessions certainly open, as the Run resources (SPEC §E6 item 4)
        /// the Run would hold.
        /// </summary>
        internal List<TrackedRunResource> HeldResources()
        {
            var held = new List<TrackedRunResource>();
            foreach (var session in _open)
            {
                if (session.Identity is not null && !session.MayBeClosed)
                {
                    held.Add(new TrackedRunResource(
                        session.Step, PrefabContentsResources.Kind, session.Identity,
                        RunResourceJournalState.Acquired));
                }
            }
            return held;
        }

        /// <summary>
        /// The node that would have opened the contents <paramref name="refValue"/>
        /// points into through its <c>prefab-contents:&lt;guid&gt;</c> scene
        /// (SPEC §G2); null when the Ref names no contents, or contents no
        /// preceding step can have left open.
        /// </summary>
        internal string? ProducerOf(JsonValue refValue)
        {
            var guid = ContentsGuidOf(refValue);
            return guid is null
                ? null
                : _open.Find(session => session.Guid is null || session.Guid == guid)?.NodeId;
        }

        private Session Opened(DryRunStepRequest step)
        {
            // An unresolvable Prefab is the open step's own diagnostic.
            string? path = null;
            if (step.Inputs.TryGetValue("prefab", out var prefab) && prefab.IsPresent &&
                _refs.Resolve<GameObject>(prefab.Value!) is { Ok: true, Value: { } asset })
            {
                path = AssetDatabase.GetAssetPath(asset);
            }
            var guid = string.IsNullOrEmpty(path) ? null : AssetDatabase.AssetPathToGUID(path);
            return new Session(
                step.StepIndex, step.NodeId,
                string.IsNullOrEmpty(guid)
                    ? null
                    : PrefabContentsResources.Data(guid!, path!));
        }

        private void Close(DryRunStepRequest save)
        {
            Session? closed = null;
            if (save.PendingProducers.TryGetValue("root", out var producer))
            {
                closed = _open.Find(session => session.NodeId == producer);
            }
            else if (save.Inputs.TryGetValue("root", out var root) && root.IsPresent &&
                ContentsGuidOf(root.Value!) is { } guid)
            {
                closed = _open.Find(session => session.Guid == guid);
            }
            if (closed is not null)
            {
                _open.Remove(closed);
                return;
            }
            // The root came from elsewhere (a find, a handle): any of the open
            // sessions may be the saved one.
            foreach (var session in _open)
            {
                session.MayBeClosed = true;
            }
        }

        // A component Ref carries its scene on the owner (SPEC §G2).
        private static string? ContentsGuidOf(JsonValue refValue)
        {
            var target = refValue.ToToken() as JObject;
            target = target?["owner"] as JObject ?? target;
            return target?["scene"] is JValue { Type: JTokenType.String } scene &&
                (string)scene.Value! is var name &&
                name.StartsWith(RefResolver.PrefabContentsPrefix, StringComparison.Ordinal)
                    ? name.Substring(RefResolver.PrefabContentsPrefix.Length)
                    : null;
        }

        private sealed class Session
        {
            internal Session(int step, string nodeId, JsonValue? identity)
            {
                Step = step;
                NodeId = nodeId;
                Identity = identity;
            }

            internal int Step { get; }
            internal string NodeId { get; }

            // Null when the opened Prefab is not known in a Dry Run.
            internal JsonValue? Identity { get; }
            internal string? Guid => PrefabContentsResources.GuidOf(Identity);
            internal bool MayBeClosed { get; set; }
        }
    }
}
