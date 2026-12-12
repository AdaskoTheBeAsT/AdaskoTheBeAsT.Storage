Feature: Google Drive Storage
  Streams resumable uploads, downloads, metadata, and rollback deletes over HTTP via WireMock.

  Scenario: Resumable upload, metadata, streaming read, and idempotent trash delete
    Given a Google Drive WireMock server configured for full lifecycle
    When I write object "images/pixel.png" with content type "image/png" to Google Drive
    Then Google Drive confirms the write receipt with ID "drive-id-1" and version "1"
    And Google Drive metadata and streaming read return the stored content for "drive-id-1"
    And deleting the Google Drive object twice trashes idempotently

  Scenario: Multi-chunk resumable upload handles 308 Resume Incomplete and reports progress
    Given a Google Drive WireMock server configured for multi-chunk 308 resumable upload
    When I write an 8 MiB plus 2048 byte payload to Google Drive with progress tracking
    Then Google Drive uploads 2 chunks matching the original payload and reports cumulative progress

  Scenario: Untrusted Location host is rejected before sending payload
    Given a Google Drive WireMock server returning an untrusted upload Location host
    When I attempt to write object "pixel.png" to Google Drive
    Then Google Drive rejects the untrusted Location with InvalidDataException and sends no PUT
