import unittest

from release_metadata import release_plan


class ReleaseMetadataTests(unittest.TestCase):
    def test_existing_or_lower_version_skips_release_builds(self):
        for tag in ("v1.8.0", "v1.8.0.0", "v1.8.0.20", "v1.10.0"):
            with self.subTest(tag=tag):
                self.assertEqual(("1.8.0", "", False),
                                 release_plan("1.8.0", "push", 90, public_tags=[tag]))

    def test_first_release_and_explicit_bump_publish_exact_version(self):
        for tags in ([], ["v1.8.0.20", "v1.8.9", "pr-3/v1.9.9-pr.3.8", "v2.0.0-manual.70"]):
            self.assertEqual(("1.8.10", "v1.8.10", False), release_plan("1.8.10", "push", 90, public_tags=tags))

    def test_preview_tags_are_unique_and_separate_from_stable(self):
        self.assertEqual(("1.8.0-pr.8.92", "pr-8/v1.8.0-pr.8.92", True), release_plan("1.8.0", "pull_request", 92, 8, pr_base_version="1.7.9"))
        self.assertEqual(("1.8.0-manual.93", "v1.8.0-manual.93", True), release_plan("1.8.0", "workflow_dispatch", 93))

    def test_pr_without_version_increase_has_no_preview(self):
        for target in ("1.8.0", "1.10.0"):
            self.assertEqual(("1.8.0", "", False),
                             release_plan("1.8.0", "pull_request", 92, 8, pr_base_version=target))

    def test_pr_requires_a_valid_target_version(self):
        with self.assertRaises(ValueError):
            release_plan("1.8.0", "pull_request", 92, 8)

    def test_invalid_base_fails_closed(self):
        with self.assertRaises(ValueError):
            release_plan("1.8.0.5", "push", 90)
