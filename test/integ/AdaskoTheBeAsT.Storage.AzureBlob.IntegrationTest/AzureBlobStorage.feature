@docker
Feature: AzureBlob storage container integration
  AzureBlobStorage round-trips objects against an Azurite Testcontainer.

  Scenario: Write, read range, copy, presign, and delete a blob in Azurite
    Given a running Azurite blob container store
    When I upload blob "integ/hello.txt" with content "Hello Azurite Blob"
    Then downloading blob "integ/hello.txt" bytes 6 to 12 should return "Azurite"
    And copying blob "integ/hello.txt" to "integ/copy.txt" should succeed
    And generating a presigned upload URL for "integ/direct.txt" should return a PUT URI
    And deleting blob "integ/hello.txt" should remove it
