Feature: OneDrive Storage
  Streams uploads, redirects, metadata, and deletes via Microsoft Graph over HTTP with WireMock.

  Scenario: Resolve drive, upload without auth leak, read metadata and stream via redirect, and delete idempotently
    Given a OneDrive WireMock server configured for full lifecycle
    When I resolve the Me drive and write object "pixel.png" to OneDrive
    Then OneDrive confirms receipt "od-item-1" without leaking Authorization to the upload URL
    And OneDrive metadata and redirected streaming read return the stored payload for "od-item-1"
    And deleting the OneDrive object twice sends If-Match and completes idempotently

  Scenario: Multi-fragment upload streams 5 MiB fragments with 202 Accepted and reports progress
    Given a OneDrive WireMock server configured for multi-fragment 5 MiB upload
    When I write a 5 MiB plus 1024 byte payload to OneDrive with progress tracking
    Then OneDrive uploads 2 fragments and reports cumulative progress
