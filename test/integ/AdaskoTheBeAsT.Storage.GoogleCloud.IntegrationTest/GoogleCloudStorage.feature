@docker
Feature: GoogleCloud storage container integration
  GoogleCloudStorage round-trips objects against a FakeGcsServer Testcontainer.

  Scenario: Write, read range, tag, copy, and delete an object in FakeGcsServer
    Given a running FakeGcsServer bucket store
    When I upload GCS object "integ/hello.txt" with content "Hello Google Cloud"
    Then downloading GCS object "integ/hello.txt" bytes 6 to 11 should return "Google"
    And tagging GCS object "integ/hello.txt" with "scan" = "clean" should persist
    And copying GCS object "integ/hello.txt" to "integ/copy.txt" should succeed
    And deleting GCS object "integ/hello.txt" should remove it
