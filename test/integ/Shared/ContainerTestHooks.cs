using Reqnroll;

namespace AdaskoTheBeAsT.Storage.IntegrationTest.Shared;

[Binding]
public sealed class ContainerTestHooks
{
    [BeforeScenario("docker", Order = 0)]
    public static void RequireContainerTestsOptIn() => ContainerTestGuard.SkipUnlessEnabled();
}
