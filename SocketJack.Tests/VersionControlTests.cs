using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.VersionControl;

namespace SocketJack.Tests;

[TestClass]
public class VersionControlTests
{
    [TestMethod]
    public void CompareKeepsEditsDistinctFromStaleCopies()
    {
        Assert.AreEqual(RevisionState.Current, RevisionControl.Compare(5, 5, false));
        Assert.AreEqual(RevisionState.Edited, RevisionControl.Compare(5, 5, true));
        Assert.AreEqual(RevisionState.Behind, RevisionControl.Compare(5, 7, false));
        Assert.AreEqual(RevisionState.Diverged, RevisionControl.Compare(5, 7, true));
        foreach (bool changed in new[] { false, true })
        {
            Assert.AreEqual(RevisionState.Offline, RevisionControl.Compare(5, null, changed));
            Assert.AreEqual(RevisionState.Ahead, RevisionControl.Compare(5, 4, changed));
        }
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => RevisionControl.Compare(-1, 0, true));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => RevisionControl.Compare(0, -1, false));
    }

    [TestMethod]
    public void OnlyCompleteMatchingDigestsProveThatContentIsUnchanged()
    {
        string digest = new string('a', 64);
        Assert.IsTrue(RevisionControl.SameContent(digest, digest.ToUpperInvariant()));
        Assert.IsFalse(RevisionControl.SameContent(digest, digest.Substring(1) + "0"));
        foreach (string invalid in new[] { null, "", "abc", digest + "a", new string('x', 64) })
            Assert.IsFalse(RevisionControl.SameContent(invalid, invalid));
    }

    [TestMethod]
    public void CommitDescriptionsKeepUnicodeAndRejectInvalidInput()
    {
        string text = new string('a', RevisionControl.MaxDescriptionLength - 2) + "🎧";
        Assert.AreEqual(text, RevisionControl.NormalizeDescription("   " + text + " "));
        Assert.AreEqual("初稿  v2", RevisionControl.NormalizeDescription("  初稿  v2 "));
        foreach (string invalid in new[] { null, "", "   ", text + "!", "\nstart", "end\r", "one\ttwo",
                     "line\u2028break", "paragraph\u2029break", "nul\0", "high\uD800", "\uDC00low" })
            Assert.ThrowsException<ArgumentException>(() => RevisionControl.NormalizeDescription(invalid));
    }

    [TestMethod]
    public void ConcurrentEditsMustUseTheirOriginalBaseAtCommitTime()
    {
        Assert.IsTrue(RevisionControl.CanCommit(0, 0));
        long original = 12;
        long head = original;
        Assert.IsTrue(RevisionControl.CanCommit(original, head));
        head++;
        Assert.IsFalse(RevisionControl.CanCommit(original, head));
        Assert.IsFalse(RevisionControl.CanCommit(head, original));
        Assert.IsFalse(RevisionControl.CanCommit(original, null));
        Assert.IsFalse(RevisionControl.CanCommit(-1, -1));
        Assert.IsFalse(RevisionControl.CanCommit(long.MaxValue, long.MaxValue));
    }

    [TestMethod]
    public void ReceiptsMustMatchTheResourceAndExactWrite()
    {
        Guid id = Guid.NewGuid();
        Assert.IsTrue(RevisionControl.VerifyReceipt(id, 0, id, 1, false));
        Assert.IsTrue(RevisionControl.VerifyReceipt(id, 8, id, 8, true));
        Assert.IsTrue(RevisionControl.VerifyReceipt(id, 8, id, 10, false, 2));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 8, id, 10, false));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 8, id, 8, false));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 8, id, 9, true));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 8, Guid.NewGuid(), 9, false));
        Assert.IsFalse(RevisionControl.VerifyReceipt(Guid.Empty, 0, Guid.Empty, 1, false));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 0, id, 0, true));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, -1, id, 1, false, 2));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, 8, id, 8, false, 0));
        Assert.IsFalse(RevisionControl.VerifyReceipt(id, long.MaxValue, id, long.MinValue, false));
        Assert.IsTrue(RevisionControl.VerifyReceipt(id, long.MaxValue - 1, id, long.MaxValue, false));
    }
}
