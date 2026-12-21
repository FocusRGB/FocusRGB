"""Hardware-free driver fixture, manifest and wire checks."""
import base64
import importlib.util
import io
import json
import pathlib
import queue
import re
import sys
import unittest
from types import SimpleNamespace

spec = importlib.util.spec_from_file_location(
    "conformance", pathlib.Path(__file__).with_name("plugin-conformance.py"))
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)

DEVICE = {"deviceId": "strip", "physicalId": "mac:001122aabbcc", "displayName": "Desk",
          "online": True, "zones": [{"zoneId": "main", "ledCount": 65536}]}


def fixture():
    version = sys.argv[1]
    device = DEVICE if version == "1.5" else DEVICE | {"zones": [
        {"zoneId": "main", "ledCount": 1, "leds": [{"id": "a", "label": "A", "x": 0, "y": 1}]}]}
    sequence = 0
    released = False
    for line in sys.stdin:
        request = json.loads(line)
        method, params = request["method"], request["params"]
        response = {"jsonrpc": "2.0", "id": request["id"]}
        if method == "initialize":
            if len(sys.argv) > 2:
                assert params["selectedDeviceIds"] == sys.argv[2:]
            else:
                assert "selectedDeviceIds" not in params
            assert params["contractVersion"] == version
            response["result"] = {"pluginId": "driver-test", "pluginVersion": "1.0.0", "contractVersion": version,
                                  "capabilities": [{"id": name, "support": "supported"} for name in
                                                   ("driver.devices", "driver.frames", "driver.status")]}
        elif method == "status/get":
            response["result"] = {"availability": "available"}
        elif method == "driver/devices/list":
            assert params == {}
            print(json.dumps({"jsonrpc": "2.0", "method": "driver/statusChanged", "params": {}}))
            response["result"] = {"devices": [device]}
        elif method == "driver/frame":
            target, = params["devices"]
            zone = target["zones"][0]
            assert target["deviceId"] == "strip" and zone["zoneId"] == "main"
            try:
                pixels = b"".join(base64.b64decode(z["rgb"], validate=True) for z in target["zones"])
            except ValueError:
                pixels = b""
            if params["sequence"] <= sequence or len(pixels) != 3 * device["zones"][0]["ledCount"]:
                response["error"] = {"code": -32602, "message": "invalid frame"}
            else:
                sequence = params["sequence"]
                response["result"] = {"outcomes": [{"deviceId": "strip", "outcome": "accepted"}]}
        elif method == "driver/release":
            assert sequence and params == {"deviceIds": ["strip"]}
            released = True
            response["result"] = {"outcomes": [{"deviceId": "strip", "outcome": "released"}]}
        else:
            assert method == "shutdown" and released
            response["result"] = {}
        print(json.dumps(response), flush=True)
        if method == "shutdown":
            return


class DriverTests(unittest.TestCase):
    def test_manifest_display_name_gate(self):
        root = pathlib.Path(__file__).resolve().parents[2]
        schema = json.loads((root / "sdk/spec/plugin-manifest.schema.json").read_text())
        manifest = json.loads((root / "tests/FocusRgb.FakePlugin/focusrgb-plugin.json").read_text())
        rule = next(item for item in schema["allOf"] if item["if"].get("required") == ["displayName"])
        self.assertEqual("1.8", rule["then"]["properties"]["contractVersion"]["const"])
        self.assertNotIn("displayName", schema["required"])
        self.assertEqual("1.8", manifest["contractVersion"])
        prop = schema["properties"]["displayName"]
        self.assertEqual((1, 128), (prop["minLength"], prop["maxLength"]))
        self.assertRegex(manifest["displayName"], prop["pattern"])
        self.assertNotRegex("   ", prop["pattern"])

    def test_driver_round_trip_at_led_limit(self):
        for version in ("1.5", "1.6", "1.7", "1.8"):
            probe.run("driver-test", 5, [sys.executable, __file__, version], version)

    def test_selected_models(self):
        probe.run("driver-test", 5, [sys.executable, __file__, "1.8", "desk"], selected=["desk"])
        for ids in ([], ["desk", "desk"], ["bad id"]):
            with self.assertRaises(probe.ProtocolError):
                probe.run("driver-test", 5, [], selected=ids)

    def test_preview_version_and_order(self):
        messages = []
        session = SimpleNamespace(_write=messages.append)
        with self.assertRaises(probe.ProtocolError):
            probe.probe_preview(session, "1.6", "supported")
        probe.probe_preview(session, "1.7", "unsupported")
        self.assertFalse(messages)
        probe.probe_preview(session, "1.7", "unverified")
        self.assertTrue(all("id" not in msg for msg in messages))
        self.assertEqual(["preview/inventory"] * 2 + ["preview/frame"] * 2 + ["preview/inventory"],
                         [msg["method"] for msg in messages])
        drivers = json.loads(b"".join(base64.b64decode(m["params"]["data"]) for m in messages[:2]))
        self.assertEqual(drivers[0]["devices"][0]["deviceId"], messages[2]["params"]["deviceId"])
        self.assertEqual([], messages[3]["params"]["zones"])

    def test_inventory_rejects_bad_geometry(self):
        led = {"id": "a", "x": 0, "y": 1}
        zone = {"zoneId": "main", "ledCount": 1, "leds": [led]}
        with self.assertRaises(probe.ProtocolError):
            probe.inventory({"devices": [DEVICE | {"zones": [zone]}]}, "1.5")
        for leds in (None, [], [led, led], [None], [{}], [led | {"id": ""}], [led | {"label": None}],
                     [led | {"label": "A" * 129}],
                     [led | {"x": True}], [led | {"y": float("nan")}], [led | {"x": 1.1}],
                     [led | {"y": -1}], [led | {"z": 0}]):
            with self.subTest(leds=leds), self.assertRaises(probe.ProtocolError):
                invalid = zone | {"leds": leds, "ledCount": 2 if leds == [led, led] else 1}
                probe.inventory({"devices": [DEVICE | {"zones": [invalid]}]})

    def test_inventory_rejects_bad_identity_and_counts(self):
        self.assertEqual([], probe.inventory({"devices": []}))
        for changes in ({"deviceId": "a" * 65}, {"physicalId": "mac:00:11:22:33:44:55"},
                        {"online": 1}, {"zones": []}, {"zones": DEVICE["zones"] * 2},
                        {"zones": DEVICE["zones"] + [{"zoneId": "other", "ledCount": 1}]},
                        *({"zones": [{"zoneId": "z", "ledCount": n}]} for n in (0, True, 65537))):
            with self.subTest(changes=changes), self.assertRaises(probe.ProtocolError):
                probe.inventory({"devices": [DEVICE | changes]})
        for devices in ([DEVICE, DEVICE | {"deviceId": "other"}], [DEVICE] * 65):
            with self.assertRaises(probe.ProtocolError):
                probe.inventory({"devices": devices})

    def test_outcomes_must_match_each_target_once(self):
        entry = {"deviceId": "strip", "outcome": "accepted"}
        for outcomes in ([entry], [entry, entry], [entry, {"deviceId": "second", "outcome": "released"}]):
            with self.assertRaises(probe.ProtocolError):
                probe.require_outcomes({"outcomes": outcomes}, ["strip", "second"], {"accepted"})

    def test_driver_schema_rgb_boundaries(self):
        path = pathlib.Path(__file__).parents[1] / "spec" / "plugin-protocol.schema.json"
        definitions = json.loads(path.read_text())["$defs"]
        pattern = definitions["driverDevice"]["properties"]["physicalId"]["pattern"]
        self.assertTrue(re.fullmatch(pattern, DEVICE["physicalId"]))
        self.assertFalse(re.fullmatch(pattern, "mac:00:11:22:33:44:55"))
        rgb = definitions["driverFrameZone"]["properties"]["rgb"]
        self.assertEqual(4 * 65536, rgb["maxLength"])
        self.assertTrue(re.fullmatch(rgb["pattern"], "/wAA" * 65536))
        for value in ("", "AAAAA", "????", "AA=="):
            self.assertFalse(re.fullmatch(rgb["pattern"], value))

    def test_line_limit_and_notification_gating(self):
        session = probe.Session.__new__(probe.Session)
        session.process = SimpleNamespace(stdin=io.StringIO())
        session.messages = queue.Queue()
        session.timeout = 1
        session.driver_status = False
        reply = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {}})
        session.messages.put(reply.ljust(1048576) + "\n")
        self.assertEqual({}, session.call(1, "status/get", {}))
        for line in (reply.ljust(1048577), '{"jsonrpc":"2.0","method":"driver/statusChanged","params":{}}'):
            session.messages.put(line + "\n")
            with self.assertRaises(probe.ProtocolError):
                session.call(1, "status/get", {})


if __name__ == "__main__":
    fixture()
