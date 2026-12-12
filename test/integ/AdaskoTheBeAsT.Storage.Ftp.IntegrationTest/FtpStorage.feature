@docker
Feature: FTPS storage Testcontainers integration
  Verifies FtpStorage against a live Explicit FTPS container with SHA-256 certificate pinning.

  Scenario: Write metadata streaming full and byte-range reads and idempotent delete over Explicit FTPS
    Given a running Explicit FTPS container with a pinned certificate
    When I write a 140000 byte payload to FTPS
    Then FTPS metadata full read and byte-range read match the payload
    And FTPS returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads
    And deleting the FTPS object twice is idempotent

  Scenario: Multi-chunk write reports progress rejects duplicate without overwrite and leaks no partials
    Given a running Explicit FTPS container with a pinned certificate
    When I write a multi-chunk 163851 byte payload to FTPS with progress
    Then FTPS progress reported completion duplicate write is rejected and no partial files remain

  Scenario: Wrong certificate SHA-256 pin is rejected during TLS handshake
    Given a running Explicit FTPS container with a pinned certificate
    Then writing to FTPS with a mismatched certificate pin fails
