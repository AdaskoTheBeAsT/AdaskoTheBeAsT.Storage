using Reqnroll;

namespace AdaskoTheBeAsT.Storage.IntegrationTest.Shared;

[Binding]
public static class ContainerTestHooks
{
    [BeforeScenario("docker", Order = 0)]
    public static void RequireContainerTestsOptIn() => ContainerTestGuard.SkipUnlessEnabled();
}
