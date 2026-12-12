Feature: FileSystem storage operations
  Local filesystem storage supports atomic writes, byte-range reads, ETag checks, copy, delete, and path jailing.

  Scenario: Write, read range, copy, and delete a file on disk
    Given a temporary filesystem storage store
    When I write "docs/sample.txt" with content "Hello FileSystem Storage" and overwrite false
    Then reading "docs/sample.txt" bytes 6 to 15 should return "FileSystem"
    And copying "docs/sample.txt" to "archive/sample.txt" should succeed
    And deleting "docs/sample.txt" should remove it from storage

  Scenario: Reject duplicate write when overwrite is disabled
    Given a temporary filesystem storage store
    When I write "dup.txt" with content "v1" and overwrite false
    Then writing "dup.txt" again with overwrite false should fail with AlreadyExists

  Scenario: Reject path traversal keys
    Given a temporary filesystem storage store
    Then requesting metadata for "../outside.txt" should fail with InvalidObjectKey
