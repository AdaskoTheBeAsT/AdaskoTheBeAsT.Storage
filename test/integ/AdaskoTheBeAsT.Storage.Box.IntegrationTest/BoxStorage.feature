Feature: Box storage WireMock integration
  Verifies BoxStorage over real loopback HTTP sockets via WireMock.Net.

  Scenario: Direct multipart upload metadata CDN redirect download and idempotent delete
    Given a Box WireMock server for direct upload download and delete
    When I write a direct payload to Box key "pixel.png"
    Then the Box receipt has id "77001" and version "3"
    And Box metadata and CDN redirect reads succeed without forwarding bearer tokens
    And deleting the Box receipt twice is idempotent

  Scenario: Large file uses chunked upload session with SHA-1 digests retry and progress
    Given a Box WireMock server for chunked upload sessions
    When I write a large payload of 20971527 bytes to Box key "archive.bin"
    Then the Box receipt has id "88002" and version "0"
    And Box received all 3 SHA-1 verified parts retried commit and reported progress
