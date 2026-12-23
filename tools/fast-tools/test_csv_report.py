"""Проверки целостности выгрузок без измерения времени в CI."""
import json
from pathlib import Path
import tempfile
import unittest

import csv_report


class CsvReportTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.write("environment.json", {"samples": 1})
        self.write("manifest.json", {"sizes": [100], "useStore": True})
        self.rows = [
            dict(size=100, pair=pair, enabled=enabled, call=call, ms=1.0, correct=True,
                 allocation=20, bytes=42, sha256=("ab" if call else "cd") * 32)
            for pair in range(-3, 1) for enabled in (False, True) for call in range(2)
        ]

    def write(self, name, data):
        (self.root / name).write_text(json.dumps(data), encoding="utf-8")

    def analyze(self, hashes=None):
        data = "\n".join(map(json.dumps, self.rows))
        (self.root / "csv.jsonl").write_text(data, encoding="utf-8")
        return csv_report.analyze(self.root, hashes)

    def test_equal_length_does_not_hide_a_different_message(self):
        self.rows[-1]["sha256"] = "ee" * 32
        with self.assertRaisesRegex(ValueError, "Different API content"):
            self.analyze()

    def test_consistent_change_in_both_variants_is_detected_between_runs(self):
        hashes = {}
        self.assertEqual(len(self.analyze(hashes)), 3)
        for row in self.rows:
            if row["call"] == 1:
                row["sha256"] = "ee" * 32
        with self.assertRaisesRegex(ValueError, "between runs"):
            self.analyze(hashes)

    def test_original_single_run_without_hashes_is_still_supported(self):
        self.write("manifest.json", {"sizes": [100]})
        for row in self.rows:
            del row["sha256"]
        self.assertEqual(self.analyze()[-1]["p50_ms"], [2.0, 2.0])
        with self.assertRaisesRegex(ValueError, "without message hashes"):
            self.analyze({})

    def test_incomplete_or_duplicate_series_are_rejected(self):
        self.rows.pop()
        with self.assertRaisesRegex(ValueError, "Incomplete matrix"):
            self.analyze()
        self.rows.append(self.rows[0])
        with self.assertRaisesRegex(ValueError, "Bad observation"):
            self.analyze()
