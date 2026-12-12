Feature: NuGet storage WireMock integration
  Verifies NuGetStorage over real loopback HTTP sockets via WireMock.Net.

  Scenario: Native nupkg discovers V3 service index writes gets metadata streams range reads and deletes idempotently
    Given a NuGet V3 WireMock server configured for native nupkg round-trip
    When I push a native nupkg "Acme.Widget" version "3.2.1" to NuGet storage
    Then the NuGet receipt has id "Acme.Widget/3.2.1" and version "3.2.1"
    And NuGet metadata full read and byte-range read match the pushed nupkg
    And deleting the NuGet receipt twice is idempotent

  Scenario: WrapContent mode packages arbitrary bytes into a nupkg and unwraps on read
    Given a NuGet WireMock server configured for WrapContent round-trip
    When I write raw bytes to NuGet storage in WrapContent mode
    Then reading back the wrapped NuGet receipt returns the original raw bytes

  Scenario: Duplicate package push returns AlreadyExists
    Given a NuGet WireMock server that returns Conflict on push
    Then pushing a package to NuGet storage fails with AlreadyExists
