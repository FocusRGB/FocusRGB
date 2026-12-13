"""Protocol 1.4 deactivation result checks."""
import importlib.util
import pathlib
import unittest

spec = importlib.util.spec_from_file_location(
    "conformance", pathlib.Path(__file__).with_name("plugin-conformance.py"))
conformance = importlib.util.module_from_spec(spec)
spec.loader.exec_module(conformance)


class DeactivationTests(unittest.TestCase):
    def test_outcomes_with_and_without_reason(self):
        for outcome in ("deactivated", "still-running", "nothing-to-deactivate", "unavailable"):
            conformance.require_deactivation({"outcome": outcome})
            conformance.require_deactivation({"outcome": outcome, "reason": {
                "code": "plugin.custom", "message": "Details"}})

    def test_invalid_results(self):
        for result in ({}, {"outcome": "released"}, {"outcome": "unavailable", "extra": 1},
                       {"outcome": "still-running", "reason": None},
                       {"outcome": "still-running", "reason": {"code": "busy"}},
                       {"outcome": "still-running", "reason": {"code": "busy", "message": 42}}):
            with self.subTest(result=result), self.assertRaises(conformance.ProtocolError):
                conformance.require_deactivation(result)
