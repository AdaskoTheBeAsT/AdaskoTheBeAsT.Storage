Feature: Artifactory storage WireMock integration
  Verifies ArtifactoryStorage over real loopback HTTP sockets via WireMock.Net.

  Scenario: Write with matrix properties and checksums round-trips metadata range reads and idempotent delete
    Given an Artifactory WireMock server configured for upload metadata range download and delete
    When I write a payload to Artifactory key "releases/2026/report.pdf"
    Then the Artifactory receipt version matches the SHA-256 digest and progress reached completion
    And Artifactory metadata full read and byte-range read match the uploaded payload
    And deleting the Artifactory receipt twice is idempotent

  Scenario: Existing artifact is rejected when overwrite is disabled and errors map cleanly
    Given an Artifactory WireMock server configured for conflict and error mapping
    Then Artifactory rejects duplicate write with AlreadyExists and maps NotFound and RangeNotSatisfiable
