#nullable enable
using System;

namespace SocketJack.VersionControl
{
    /// <summary>Relationship of a local working copy to its authoritative revision.</summary>
    public enum RevisionState
    {
        /// <summary>The latest revision is unknown. Keep local edits pending.</summary>
        Offline,
        /// <summary>The working copy matches the latest revision.</summary>
        Current,
        /// <summary>Only the working copy has changed.</summary>
        Edited,
        /// <summary>A newer revision is available and the working copy is clean.</summary>
        Behind,
        /// <summary>The working copy has edits based on an older revision.</summary>
        Diverged,
        /// <summary>The server reports an earlier revision than the local base. Recheck the source.</summary>
        Ahead
    }

    /// <summary>Stateless checks for edits and optimistic commits to a linear revision history.</summary>
    /// <remarks>
    /// Revision zero denotes a new resource. Keep each edit's original base and content fingerprint
    /// until the server confirms its commit. The host owns authorization, storage and synchronization.
    /// </remarks>
    public static class RevisionControl
    {
        /// <summary>Maximum length of a trimmed commit description in UTF-16 code units.</summary>
        public const int MaxDescriptionLength = 160;

        /// <summary>Compare the original base of an edit with the current head, or null when offline.</summary>
        public static RevisionState Compare(long baseRevision, long? latestRevision, bool hasChanges)
        {
            if (baseRevision < 0) throw new ArgumentOutOfRangeException(nameof(baseRevision));
            if (latestRevision < 0) throw new ArgumentOutOfRangeException(nameof(latestRevision));
            if (!latestRevision.HasValue) return RevisionState.Offline;
            if (latestRevision < baseRevision) return RevisionState.Ahead;
            if (latestRevision > baseRevision) return hasChanges ? RevisionState.Diverged : RevisionState.Behind;
            return hasChanges ? RevisionState.Edited : RevisionState.Current;
        }

        /// <summary>Match SHA-256 hex fingerprints. Unknown or malformed values never prove equality.</summary>
        public static bool SameContent(string? left, string? right)
        {
            return IsFingerprint(left) && IsFingerprint(right) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFingerprint(string? value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        /// <summary>Trim a single-line description without truncating the author's text.</summary>
        /// <exception cref="ArgumentException">The text is empty, too long, malformed or contains control characters.</exception>
        public static string NormalizeDescription(string? description)
        {
            if (description == null) throw new ArgumentException("Describe the change.", nameof(description));
            for (int i = 0; i < description.Length; i++)
            {
                char c = description[i];
                if (char.IsControl(c) || c == '\u2028' || c == '\u2029')
                    throw new ArgumentException("Use a single line without control characters.", nameof(description));
                if (!char.IsSurrogate(c)) continue;
                if (!char.IsSurrogatePair(description, i))
                    throw new ArgumentException("The description contains invalid Unicode.", nameof(description));
                i++;
            }
            string trimmed = description.Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxDescriptionLength)
                throw new ArgumentException($"Describe the change in 1 to {MaxDescriptionLength} characters.", nameof(description));
            return trimmed;
        }

        /// <summary>Check for an exact known base with room to advance. Recheck atomically when writing the commit.</summary>
        public static bool CanCommit(long expectedRevision, long? latestRevision)
        {
            return expectedRevision >= 0 && expectedRevision < long.MaxValue && expectedRevision == latestRevision;
        }

        /// <summary>Check that a receipt names the same resource and the exact expected resulting revision.</summary>
        /// <param name="expectedId">Resource originally selected for the commit.</param>
        /// <param name="expectedRevision">Base provided with the request.</param>
        /// <param name="returnedId">Resource identified in the response.</param>
        /// <param name="returnedRevision">Head reported by the server.</param>
        /// <param name="unchanged">True only for a confirmed content match on an existing resource.</param>
        /// <param name="revisionCount">Number of revisions a successful write would append atomically.</param>
        /// <remarks>Authenticate the response and verify content separately before accepting the receipt.</remarks>
        public static bool VerifyReceipt(Guid expectedId, long expectedRevision, Guid returnedId,
            long returnedRevision, bool unchanged, int revisionCount = 1)
        {
            if (expectedId == Guid.Empty || expectedId != returnedId || expectedRevision < 0 ||
                returnedRevision <= 0 || revisionCount < 1) return false;
            return unchanged ? returnedRevision == expectedRevision : returnedRevision - expectedRevision == revisionCount;
        }
    }
}
