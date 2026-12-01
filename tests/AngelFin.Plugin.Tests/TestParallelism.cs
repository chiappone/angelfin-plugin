using Xunit;

// The enforcement/matching tests share singletons (PendingBindingRegistry.Shared,
// SessionClaimRegistry.Shared, ActivityLog.Shared). Cross-class parallelism makes
// one class's Reset() wipe another class's fixture mid-test (flaky dashboard
// renders). The suite is ~150ms, so run test classes serially.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
