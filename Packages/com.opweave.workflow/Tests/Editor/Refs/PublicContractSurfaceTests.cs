#nullable enable

// T-W2.3-08 [Core] API-compatibility guard and independence evidence
// (local:T-W2.3-08:public-scene-ref-resolution): the SPEC §G2 /
// 2026-11-27 OD-04 public surface diff on IRefResolver is exactly one
// additive member — ResolveScene — and this independent fixture
// assembly is not a friend of OpWeave.UnityAdapter, so compiling and
// running it proves the contract needs no InternalsVisibleTo seam.
// IRefResolver lives in the UnityEditor-bound OpWeave.UnityAdapter
// assembly, so the reflection guard runs in EditMode even though the
// SPEC clause is [Core]; there is no engine API call in it.
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.UnityAdapter;
using UnityEngine.SceneManagement;

namespace OpWeave.UnityAdapter.PublicContract.Tests
{
    internal sealed class PublicContractSurfaceTests
    {
        // SPEC §G2 (OD-04): the public IRefResolver surface is exactly the
        // pre-existing Resolve<T> and ToRef members plus the one added
        // ResolveScene — the diff is a single member, no more.
        [Test]
        public void IRefResolver_DeclaresExactlyTheSpecMembers()
        {
            var methods = typeof(IRefResolver).GetMethods();
            Assert.AreEqual(3, methods.Length,
                "IRefResolver must declare exactly Resolve, ResolveScene " +
                "and ToRef — the OD-04 diff is the single ResolveScene member");
            Assert.AreEqual(0, typeof(IRefResolver).GetProperties().Length);
            Assert.AreEqual(0, typeof(IRefResolver).GetEvents().Length);

            var resolve = typeof(IRefResolver).GetMethod(nameof(IRefResolver.Resolve));
            Assert.IsNotNull(resolve);
            Assert.IsTrue(resolve!.IsGenericMethodDefinition);
            Assert.AreEqual(1, resolve.GetGenericArguments().Length);
            Assert.IsTrue(resolve.ReturnType.IsGenericType);
            Assert.AreEqual(
                typeof(Result<>), resolve.ReturnType.GetGenericTypeDefinition());
            var resolveParameters = resolve.GetParameters();
            Assert.AreEqual(1, resolveParameters.Length);
            Assert.AreEqual(typeof(JsonValue), resolveParameters[0].ParameterType);

            var resolveScene =
                typeof(IRefResolver).GetMethod(nameof(IRefResolver.ResolveScene));
            Assert.IsNotNull(resolveScene);
            Assert.IsFalse(resolveScene!.IsGenericMethodDefinition);
            Assert.AreEqual(typeof(Result<Scene>), resolveScene.ReturnType);
            var sceneParameters = resolveScene.GetParameters();
            Assert.AreEqual(1, sceneParameters.Length);
            Assert.AreEqual(typeof(JsonValue), sceneParameters[0].ParameterType);
            Assert.AreEqual("sceneRef", sceneParameters[0].Name);

            var toRef = typeof(IRefResolver).GetMethod(nameof(IRefResolver.ToRef));
            Assert.IsNotNull(toRef);
            Assert.AreEqual(typeof(JsonValue), toRef!.ReturnType);
            var toRefParameters = toRef.GetParameters();
            Assert.AreEqual(2, toRefParameters.Length);
            Assert.AreEqual(
                typeof(UnityEngine.Object), toRefParameters[0].ParameterType);
            Assert.AreEqual(typeof(string), toRefParameters[1].ParameterType);
        }

        // The independent-assembly evidence is void if this assembly is a
        // friend of OpWeave.UnityAdapter: every member the fixture used —
        // IRefResolver.ResolveScene, the RefResolver() ctor and the
        // PrefabContentsLookup delegate — must be reachable through the
        // public surface only.
        [Test]
        public void FixtureAssembly_IsNotAFriendOfUnityAdapter()
        {
            var adapter = typeof(IRefResolver).Assembly;
            var friends = adapter
                .GetCustomAttributes(typeof(InternalsVisibleToAttribute), false)
                .Cast<InternalsVisibleToAttribute>()
                .Select(a => a.AssemblyName)
                .ToArray();
            var fixtureName =
                typeof(PublicContractSurfaceTests).Assembly.GetName().Name;
            CollectionAssert.DoesNotContain(friends, fixtureName);
        }

        [Test]
        public void EveryMemberTheFixtureUses_IsPublic()
        {
            Assert.IsTrue(typeof(IRefResolver).IsPublic);
            Assert.IsTrue(typeof(RefResolver).IsPublic);
            Assert.IsTrue(typeof(PrefabContentsLookup).IsPublic);
            Assert.IsTrue(
                typeof(IRefResolver).GetMethod("ResolveScene")!.IsPublic);
            Assert.IsTrue(
                typeof(RefResolver).GetMethod("ResolveScene")!.IsPublic);
            var ctor = typeof(RefResolver).GetConstructor(
                BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(PrefabContentsLookup) }, null);
            Assert.IsNotNull(ctor,
                "the fixture constructs RefResolver through the public " +
                "PrefabContentsLookup ctor");
        }
    }
}
