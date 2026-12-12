@docker
Feature: AwsS3 storage container integration
  AwsS3Storage round-trips objects against a MinIO Testcontainer.

  Scenario: Write, read range, tag, copy, presign, and delete an object in MinIO
    Given a running MinIO S3 bucket store
    When I upload S3 object "integ/hello.txt" with content "Hello MinIO S3"
    Then downloading S3 object "integ/hello.txt" bytes 6 to 10 should return "MinIO"
    And tagging S3 object "integ/hello.txt" with "scan" = "clean" should persist
    And copying S3 object "integ/hello.txt" to "integ/copy.txt" should succeed
    And generating an S3 presigned upload URL for "integ/direct.txt" should return a PUT URI
    And deleting S3 object "integ/hello.txt" should remove it
