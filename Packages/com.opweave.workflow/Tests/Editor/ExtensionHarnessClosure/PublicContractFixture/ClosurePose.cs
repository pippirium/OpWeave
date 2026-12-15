#nullable enable

// T-W2.10-06 [Edit] fixture: the CLR value and codec an independent
// fixture assembly contributes — the §X.6 TypeProvider + Codec half of
// the harness lifecycle closure. This assembly is not a friend of any
// OpWeave assembly (no InternalsVisibleTo names it), so everything here
// compiles through the public contract surface alone — which is exactly
// what an external extension author's own test assembly sees. The
// assembly sits inside com.opweave.workflow, though, so its candidates
// resolve OperationOrigin.Standard, not extension provenance.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;

namespace OpWeave.ExtensionClosure.Fixture
{
    /// <summary>
    /// The custom CLR value the fixture's custom Type ID carries —
    /// a 3-axis pose, deliberately not a UnityEngine type so only the
    /// Codec path can produce it.
    /// </summary>
    public readonly struct ClosurePose
    {
        public ClosurePose(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public double X { get; }
        public double Y { get; }
        public double Z { get; }
    }

    /// <summary>
    /// <see cref="IClrValueCodec{T}"/> for <see cref="ClosurePose"/>: values
    /// are <c>{"x":…,"y":…,"z":…}</c> objects whose members are JSON
    /// numbers — integer tokens are admitted and converted to Double on
    /// Normalize (SPEC §B7.1's single normal form), so different spellings
    /// of one value reduce to identical canonical bytes.
    /// </summary>
    public sealed class ClosurePoseCodec : IClrValueCodec<ClosurePose>
    {
        internal static readonly ClosurePoseCodec Instance = new ClosurePoseCodec();

        private static readonly string[] s_axes = { "x", "y", "z" };

        public IReadOnlyList<Diagnostic> Validate(JsonValue value, PortConstraints? constraints)
        {
            var diagnostics = new List<Diagnostic>();
            var token = value.ToToken();
            if (token.Type != JTokenType.Object)
            {
                diagnostics.Add(ErrorCodes.Create(
                    ErrorCodes.OW_TYPE_003, "Value is not a closure pose object."));
                return diagnostics;
            }
            var obj = (JObject)token;
            foreach (var axis in s_axes)
            {
                var member = obj[axis];
                if (member is null ||
                    (member.Type != JTokenType.Integer && member.Type != JTokenType.Float))
                {
                    diagnostics.Add(ErrorCodes.Create(
                        ErrorCodes.OW_TYPE_003,
                        $"Member '{axis}' is missing or not a number.",
                        jsonPath: "$." + axis));
                }
            }
            return diagnostics;
        }

        public ClosurePose FromJson(JsonValue value)
        {
            var token = value.ToToken();
            if (token.Type != JTokenType.Object)
            {
                throw new InvalidOperationException(
                    "A closure pose value must be a JSON object.");
            }
            var obj = (JObject)token;
            return new ClosurePose(
                Axis(obj, "x"), Axis(obj, "y"), Axis(obj, "z"));
        }

        public JsonValue ToJson(ClosurePose value) => JsonValue.From(new JObject
        {
            ["x"] = new JValue(value.X),
            ["y"] = new JValue(value.Y),
            ["z"] = new JValue(value.Z),
        });

        // SPEC §B7.1 item 2: a CLR codec's Normalize is ToJson∘FromJson —
        // deterministic, idempotent and round-trip identical.
        public JsonValue Normalize(JsonValue value) => ToJson(FromJson(value));

        private static double Axis(JObject obj, string name)
        {
            var member = obj[name];
            if (member is null ||
                (member.Type != JTokenType.Integer && member.Type != JTokenType.Float))
            {
                throw new InvalidOperationException(
                    $"A closure pose member '{name}' must be a JSON number.");
            }
            return member.Value<double>();
        }
    }
}
