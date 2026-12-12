@docker
Feature: SFTP storage Testcontainers integration
  Verifies SftpStorage against a live atmoz/sftp container with pinned SHA-256 host-key verification.

  Scenario: Write metadata streaming full and byte-range reads and idempotent delete
    Given a running SFTP container with a pinned host key
    When I write a 140000 byte payload to SFTP
    Then SFTP metadata full read and byte-range read match the payload
    And SFTP returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads
    And deleting the SFTP object twice is idempotent

  Scenario: Multi-chunk write reports progress rejects duplicate without overwrite and leaks no partials
    Given a running SFTP container with a pinned host key
    When I write a multi-chunk 163849 byte payload to SFTP with progress
    Then SFTP progress reported completion duplicate write is rejected and no partial files remain

  Scenario: Wrong host-key SHA-256 fingerprint is rejected
    Given a running SFTP container with a pinned host key
    Then writing to SFTP with a mismatched host-key fingerprint fails
