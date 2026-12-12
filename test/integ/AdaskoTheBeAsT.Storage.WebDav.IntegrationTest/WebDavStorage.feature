Feature: WebDAV storage integration
  Verifies WebDavStorage over WireMock.Net loopback HTTP sockets and optionally against a live WebDAV container.

  Scenario: MKCOL partial PUT atomic MOVE round-trips metadata range reads and idempotent delete over WireMock
    Given a WebDAV WireMock server configured for upload metadata range download and delete
    When I write a payload to WebDAV key "docs/2026/sample.bin"
    Then the WebDAV receipt has ETag "dav-etag-1" and progress reached completion
    And WebDAV metadata full read and byte-range read match the uploaded payload
    And deleting the WebDAV receipt twice is idempotent

  Scenario: MOVE precondition failure cleans up partial file and throws AlreadyExists over WireMock
    Given a WebDAV WireMock server where MOVE returns PreconditionFailed
    Then writing to WebDAV fails with AlreadyExists and deletes the partial object

  @docker
  Scenario: Live WebDAV container round-trips write metadata range reads and idempotent delete
    Given a running WebDAV container
    When I write a payload to WebDAV key "live/container.bin"
    Then WebDAV metadata full read and byte-range read match the uploaded payload
    And deleting the WebDAV receipt twice is idempotent
