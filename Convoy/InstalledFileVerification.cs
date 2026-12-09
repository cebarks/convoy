using System;
using System.Collections.Generic;
using System.Linq;

namespace Convoy
{
    public enum InstalledFileIssueKind { Missing, Mismatched, Unverifiable }

    public sealed class InstalledFileIssue
    {
        public string Path { get; }
        public IReadOnlyList<long> ModIds { get; }
        public InstalledFileIssueKind Kind { get; }
        public bool CanRepair => BlockReason == null;
        public string? BlockReason { get; }
        internal DeliveryAsset? Expected { get; }
        internal DeliveryAsset? Observed { get; }

        internal InstalledFileIssue(string path, IEnumerable<long> modIds, InstalledFileIssueKind kind,
            string? blockReason, DeliveryAsset? expected, DeliveryAsset? observed)
        {
            Path = path; ModIds = Array.AsReadOnly(modIds.ToArray()); Kind = kind;
            BlockReason = blockReason; Expected = expected; Observed = observed;
        }
    }

    public sealed class InstalledFileVerification
    {
        public DeliveryManifest Catalog => Captured.Catalog;
        public IReadOnlyList<InstalledFileIssue> Issues { get; }
        public IReadOnlyList<long> RevisionChangedModIds { get; }
        internal SyncPlan.ExecutionInput Captured { get; }

        internal InstalledFileVerification(SyncPlan.ExecutionInput captured, IEnumerable<InstalledFileIssue> issues,
            IEnumerable<long> revisionChangedModIds)
        {
            Captured = captured;
            Issues = Array.AsReadOnly(issues.ToArray());
            RevisionChangedModIds = Array.AsReadOnly(revisionChangedModIds.ToArray());
        }
    }
}
