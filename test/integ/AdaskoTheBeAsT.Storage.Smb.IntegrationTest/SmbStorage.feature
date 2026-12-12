@docker
Feature: SMB storage Testcontainers integration
  Verifies SmbStorage against a live Samba container over SMB2/SMB3.

  Scenario: Write metadata streaming full and byte-range reads and idempotent delete
    Given a running SMB container
    When I write a 140000 byte payload to SMB with progress
    Then SMB metadata full read and byte-range read match the payload
    And SMB returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads
    And deleting the SMB object twice is idempotent

  Scenario: Duplicate write without overwrite is rejected while overwrite succeeds
    Given a running SMB container
    When I write a 140000 byte payload to SMB with progress
    Then duplicate SMB write without overwrite throws AlreadyExists and overwrite succeeds
