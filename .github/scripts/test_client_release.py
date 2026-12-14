import unittest

from client_release import client_entries, metadata_release_tag, release_notes, release_parts


CHANGELOG = """# Changelog

## Unreleased

### Added

- Web server: **Client Access** issues client credentials.
- Client: Settings › **Update source** names the
  repository updates come from.

### Fixed

- Client: a fix.
- Web server: a client can only change itself.

## IL2-SRS 1.0.6.0-beta.1

### Added

- Client: an older change.
"""


class TagTests(unittest.TestCase):
    def test_reads_the_release_tag(self):
        source = 'public const string Version = "1.0.6.0";\npublic const string ReleaseTag = "1.0.6.0-beta.1";'
        self.assertEqual(metadata_release_tag(source), "1.0.6.0-beta.1")

    def test_an_empty_release_tag_is_the_version(self):
        source = 'public const string Version = "1.0.6.0";\npublic const string ReleaseTag = "";'
        self.assertEqual(metadata_release_tag(source), "1.0.6.0")

    def test_a_beta_build(self):
        self.assertEqual(
            release_parts("client-v1.0.6.0-beta.1-asken.1", "1.0.6.0-beta.1"),
            ("1.0.6.0-beta.1-asken.1", "asken.1", True),
        )

    def test_a_stable_build(self):
        self.assertEqual(
            release_parts("client-v1.0.6.0-asken.12", "1.0.6.0"),
            ("1.0.6.0-asken.12", "asken.12", False),
        )

    def test_a_tag_for_another_release_is_refused(self):
        with self.assertRaises(ValueError):
            release_parts("client-v1.0.6.0-asken.1", "1.0.6.0-beta.1")

    def test_malformed_tags_are_refused(self):
        for tag in ["client-v1.0.6.0", "client-v1.0.6.0-asken.0", "web-v1.0.6.0-asken.1",
                    "client-v1.0.6.0-other.1", "client-1.0.6.0-asken.1", "client-v1.0.6.0-asken.1x"]:
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release_parts(tag, "1.0.6.0")


class NotesTests(unittest.TestCase):
    def test_takes_the_unreleased_entries_that_are_not_the_web_servers(self):
        self.assertEqual(
            client_entries(CHANGELOG),
            {
                "Added": ["Client: Settings › **Update source** names the repository updates come from."],
                "Fixed": ["Client: a fix."],
            },
        )

    def test_notes_say_where_updates_come_from_and_how_to_go_back(self):
        notes = release_notes("1.0.6.0-asken.1", "IL2-SimpleRadioStandalone-1.0.6.0-asken.1.zip", "abc",
                              "IL2-SRS-AutoUpdater.exe", "def", client_entries(CHANGELOG))
        self.assertIn("Asken/IL2-SimpleRadioStandalone", notes)
        self.assertIn("riaanjutte/IL2-SimpleRadioStandalone", notes)
        self.assertIn("`abc`", notes)
        self.assertIn("`def`", notes)
        self.assertNotIn("Client Access", notes)


if __name__ == "__main__":
    unittest.main()
