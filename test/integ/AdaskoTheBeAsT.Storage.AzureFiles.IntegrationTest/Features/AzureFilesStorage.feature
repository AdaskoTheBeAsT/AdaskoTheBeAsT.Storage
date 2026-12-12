Feature: Azure Files Storage
  Streams objects to and from Azure Files SMB shares over HTTP via WireMock.

  Scenario: Write, read metadata, stream full and partial range, and delete an object
    Given an Azure Files WireMock server is configured for write, read, metadata, and delete
    When I write object "images/pixel.png" with content type "image/png" to Azure Files
    Then Azure Files confirms the write receipt for "images/pixel.png"
    And Azure Files metadata for "images/pixel.png" matches the stored object
    And Azure Files streams both full content and byte range 0 to 10 for "images/pixel.png"
    And deleting the Azure Files object sends a DELETE request

  Scenario: Multi-chunk upload writes 4 MiB ranges and reports progress
    Given an Azure Files WireMock server is configured for multi-chunk upload
    When I write a 4 MiB plus 1024 byte payload to Azure Files with progress tracking
    Then Azure Files uploads 2 ranges matching the original payload and reports cumulative progress

  Scenario: Rename conflict maps to AlreadyExists and cleans up partial file
    Given an Azure Files WireMock server that returns 409 Conflict on rename
    When I attempt to write object "dup.bin" without overwrite to Azure Files
    Then Azure Files throws StorageException with error AlreadyExists and deletes the partial file

  Scenario: Missing object maps to NotFound
    Given an Azure Files WireMock server that returns 404 NotFound for "missing.bin"
    When I attempt to open read for "missing.bin" from Azure Files
    Then Azure Files throws StorageException with error NotFound
