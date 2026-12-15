#nullable enable

// T-W5.3-17 [Edit] tests (SPEC §H7 item 3): the bounded remembered-
// decision map of OpWeave.DocumentServices — a decided revision asks no
// second time while nothing intervened, a moved sync state retires every
// key under its path, and a full map sheds dead weight rather than
// growing without limit.
using NUnit.Framework;
using OpWeave.DocumentServices;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class DocumentDecisionMemoryTests
    {
        [Test]
        public void TryRemember_MissThenHit()
        {
            var memory = new DocumentDecisionMemory();
            Assert.IsFalse(memory.TryRemember("p|r|o|b", out _));
            memory.Remember("p|r|o|b", DocumentSyncChoice.OverwriteJson);
            Assert.IsTrue(memory.TryRemember("p|r|o|b", out var choice));
            Assert.AreEqual(DocumentSyncChoice.OverwriteJson, choice);
        }

        [Test]
        public void Forget_RemovesOnlyThePathPrefix()
        {
            var memory = new DocumentDecisionMemory();
            memory.Remember("a/x.json|r|o|b", DocumentSyncChoice.ReloadJson);
            memory.Remember("a/x.json|r2|o|b", DocumentSyncChoice.Cancel);
            memory.Remember("b/y.json|r|o|b", DocumentSyncChoice.ReloadJson);
            memory.Forget("a/x.json");
            Assert.AreEqual(1, memory.Count);
            Assert.IsTrue(memory.TryRemember("b/y.json|r|o|b", out _));
        }

        [Test]
        public void Remember_FullMapShedsDeadWeight()
        {
            var memory = new DocumentDecisionMemory();
            for (var i = 0; i < 512; i++)
            {
                memory.Remember(
                    "p" + i + "|r|o|b", DocumentSyncChoice.Cancel);
            }
            Assert.AreEqual(512, memory.Count);
            memory.Remember("fresh|r|o|b", DocumentSyncChoice.ReloadJson);
            Assert.AreEqual(1, memory.Count,
                "a full map sheds it all rather than growing unbounded");
            Assert.IsTrue(memory.TryRemember("fresh|r|o|b", out _));
        }

        [Test]
        public void Clear_EmptiesTheMap()
        {
            var memory = new DocumentDecisionMemory();
            memory.Remember("p|r|o|b", DocumentSyncChoice.Cancel);
            memory.Clear();
            Assert.AreEqual(0, memory.Count);
        }
    }
}
