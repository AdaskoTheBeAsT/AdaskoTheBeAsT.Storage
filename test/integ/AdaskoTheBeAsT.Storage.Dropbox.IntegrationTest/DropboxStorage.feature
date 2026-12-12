Feature: Dropbox storage WireMock integration
  Verifies DropboxStorage over real loopback HTTP sockets via WireMock.Net.

  Scenario: Upload session round-trips metadata streaming range reads and idempotent revision delete
    Given a Dropbox WireMock server for single-chunk upload download and delete
    When I write a payload to Dropbox key "images/pixel.png"
    Then the Dropbox receipt has id "id:abc123" and version "015f00001"
    And Dropbox metadata and full and partial range reads match the uploaded payload
    And deleting the Dropbox receipt twice is idempotent

  Scenario: Multi-chunk upload session appends eight mebibyte chunk finishes and reports progress
    Given a Dropbox WireMock server for multi-chunk upload sessions
    When I write a multi-chunk payload of 8392704 bytes to Dropbox key "files/big.bin"
    Then the Dropbox receipt has id "id:multi99" and version "015f00099"
    And Dropbox progress reported both chunks and WireMock reassembled the exact payload
