import unittest

from web_server_release import metadata_version, release_notes, release_version, web_server_entries


CHANGELOG = """# Changelog

## Unreleased

### Added

- Web server: **Client Access** issues client credentials.
- Client: a new button.
- Web server: plugins can define
  client roles.

### Fixed

- Web server: a client can only change itself.

## IL2-SRS 1.0.6.0-beta.1

### Added

- Web server: **Integrations** post to Discord.
"""


class TagTests(unittest.TestCase):
    def test_reads_the_version_from_release_metadata(self):
        source = 'public const string Version = "1.0.6.0";\npublic const string MinimumProtocolVersion = "1.0.0.0";'
        self.assertEqual(metadata_version(source), "1.0.6.0")

    def test_accepts_a_tag_for_the_current_version(self):
        self.assertEqual(release_version("web-v1.0.6.0-asken.1", "1.0.6.0"), "1.0.6.0-asken.1")
        self.assertEqual(release_version("web-v1.0.6.0-asken.12", "1.0.6.0"), "1.0.6.0-asken.12")

    def test_refuses_a_tag_for_another_version(self):
        with self.assertRaisesRegex(ValueError, "ReleaseMetadata.cs says 1.0.6.0"):
            release_version("web-v1.0.5.1-asken.1", "1.0.6.0")

    def test_refuses_other_tag_shapes(self):
        for tag in ["v1.0.6.0", "web-v1.0.6.0", "web-v1.0.6-asken.1", "web-v1.0.6.0-asken.0", "web-v1.0.6.0-beta.1"]:
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release_version(tag, "1.0.6.0")


class NotesTests(unittest.TestCase):
    def test_takes_only_unreleased_web_server_entries(self):
        entries = web_server_entries(CHANGELOG)
        self.assertEqual(
            entries,
            {
                "Added": ["**Client Access** issues client credentials.", "Plugins can define client roles."],
                "Fixed": ["A client can only change itself."],
            },
        )

    def test_notes_list_changes_install_and_checksum(self):
        notes = release_notes(
            "1.0.6.0-asken.1", "IL2-SRS-Server-Web-1.0.6.0-asken.1-win-x64.zip", "ab" * 32,
            web_server_entries(CHANGELOG),
        )
        self.assertIn("### Added\n\n- **Client Access** issues client credentials.", notes)
        self.assertIn("### Fixed\n\n- A client can only change itself.", notes)
        self.assertNotIn("Integrations", notes)
        self.assertNotIn("new button", notes)
        self.assertIn(".\\Install-WindowsService.ps1", notes)
        self.assertIn("`" + "ab" * 32 + "`", notes)

    def test_notes_say_so_when_there_are_no_web_server_changes(self):
        notes = release_notes("1.0.6.0-asken.2", "x.zip", "00", {})
        self.assertIn("lists no web server changes", notes)


if __name__ == "__main__":
    unittest.main()
