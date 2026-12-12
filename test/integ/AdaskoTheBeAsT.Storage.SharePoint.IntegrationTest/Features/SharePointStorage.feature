Feature: SharePoint Storage
  Streams uploads, downloads, metadata, and deletes via Microsoft Graph over HTTP with WireMock.

  Scenario: Graph session upload, metadata, redirected streaming read, and If-Match delete
    Given a SharePoint WireMock server configured for full lifecycle
    When I write object "pixel.png" to SharePoint
    Then SharePoint confirms receipt "item-123" with ETag "etag-v1" without leaking Authorization
    And SharePoint metadata and redirected streaming read return the stored payload for "item-123"
    And deleting the SharePoint item sends DELETE with If-Match

  Scenario: Multi-fragment upload session streams 5 MiB fragments and reports progress
    Given a SharePoint WireMock server configured for multi-fragment 5 MiB upload
    When I write a 5 MiB plus 1234 byte payload to SharePoint with progress tracking
    Then SharePoint uploads 2 fragments matching the payload and reports cumulative progress

  Scenario: Non-HTTPS upload session URL is rejected before sending payload
    Given a SharePoint WireMock server returning a non-HTTPS upload session URL
    When I attempt to write object "test.png" to SharePoint
    Then SharePoint rejects the insecure URL with InvalidDataException and sends no PUT
