using System;
using Xunit;

namespace AdaskoTheBeAsT.Storage.IntegrationTest.Shared;

internal static class ContainerTestGuard
{
    internal const string OptInEnvVar = "STORAGE_RUN_CONTAINER_TESTS";

    internal static bool IsEnabled =>
        string.Equals(
            Environment.GetEnvironmentVariable(OptInEnvVar),
            "true",
            StringComparison.OrdinalIgnoreCase);

    internal static void SkipUnlessEnabled() =>
        Assert.SkipUnless(
            IsEnabled,
            $"Set {OptInEnvVar}=true to run Testcontainers integration tests.");
}
