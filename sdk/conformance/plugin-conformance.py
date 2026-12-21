#!/usr/bin/env python3
"""Drive a plugin executable through the FocusRGB 1.8 protocol using only Python's standard library."""

import argparse
import base64
import json
import queue
import re
import subprocess
import sys
import threading
import time


MAX_LINE_BYTES = 1024 * 1024
SUPPORT = {"supported", "unverified", "unsupported"}


class ProtocolError(RuntimeError):
    pass


class Session:
    def __init__(self, command: list[str], timeout: float):
        self.driver_status = False
        self.timeout = timeout
        self.stderr: list[str] = []
        self.messages: queue.Queue[str | None] = queue.Queue()
        self.process = subprocess.Popen(
            command,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        threading.Thread(target=self._read_stdout, daemon=True).start()
        threading.Thread(target=self._read_stderr, daemon=True).start()

    def _read_stdout(self) -> None:
        assert self.process.stdout is not None
        for line in self.process.stdout:
            self.messages.put(line)
        self.messages.put(None)

    def _read_stderr(self) -> None:
        assert self.process.stderr is not None
        self.stderr.extend(line.rstrip() for line in self.process.stderr)

    def call(self, request_id: int, method: str, parameters: dict, *, invalid=False) -> dict:
        timeout = self.timeout
        if method.startswith("driver/"):
            timeout = min(timeout, 0.5 if method == "driver/frame" else 5)
        deadline = time.monotonic() + timeout
        request = {"jsonrpc": "2.0", "id": request_id, "method": method, "params": parameters}
        if method == "driver/frame":
            # A large frame can fill the pipe before a stalled child reads it.
            watchdog = threading.Timer(timeout, self.process.kill)
            watchdog.start()
            try:
                self._write(request)
            finally:
                watchdog.cancel()
        else:
            self._write(request)
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise ProtocolError(f"{method} timed out after {timeout:g} seconds")
            try:
                line = self.messages.get(timeout=remaining)
            except queue.Empty as exception:
                raise ProtocolError(f"{method} timed out after {timeout:g} seconds") from exception
            if line is None:
                raise ProtocolError(f"plugin exited while waiting for {method}")
            if len(line.removesuffix("\n").encode("utf-8")) > MAX_LINE_BYTES:
                raise ProtocolError("plugin wrote a protocol line larger than 1 MiB")
            try:
                message = json.loads(line)
            except json.JSONDecodeError as exception:
                raise ProtocolError(f"plugin stdout was not JSON: {exception}") from exception
            if not isinstance(message, dict) or message.get("jsonrpc") != "2.0":
                raise ProtocolError("plugin returned an invalid JSON-RPC message")
            if "method" in message and "id" not in message:
                if message["method"] == "driver/statusChanged":
                    if not self.driver_status or message != {
                            "jsonrpc": "2.0", "method": "driver/statusChanged", "params": {}}:
                        raise ProtocolError("invalid or unnegotiated driver/statusChanged")
                    continue
                if message["method"] != "status/changed" or not isinstance(message.get("params"), dict):
                    raise ProtocolError(f"plugin sent unknown notification {message.get('method')!r}")
                continue
            if type(message.get("id")) is not int or message["id"] != request_id:
                raise ProtocolError(f"plugin returned unexpected response id {message.get('id')!r}")
            if invalid:
                error = message.get("error")
                if (set(message) != {"jsonrpc", "id", "error"} or not isinstance(error, dict)
                        or error.get("code") != -32602 or not isinstance(error.get("message"), str)):
                    raise ProtocolError(f"{method} must reject invalid parameters with -32602")
                return error
            if "error" in message:
                raise ProtocolError(f"{method} returned JSON-RPC error: {message['error']}")
            if set(message) != {"jsonrpc", "id", "result"} or not isinstance(message["result"], dict):
                raise ProtocolError(f"{method} returned no object result")
            return message["result"]

    def _write(self, message: dict) -> None:
        assert self.process.stdin is not None
        line = json.dumps(message, separators=(",", ":"))
        if len(line.encode("utf-8")) > MAX_LINE_BYTES:
            raise ProtocolError("conformance request exceeded 1 MiB")
        self.process.stdin.write(line + "\n")
        self.process.stdin.flush()

    def close(self) -> None:
        if self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=1)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait(timeout=1)
        for stream in (self.process.stdin, self.process.stdout, self.process.stderr):
            stream.close()


def require_string(value: object, path: str) -> str:
    if not isinstance(value, str) or not value:
        raise ProtocolError(f"{path} must be a non-empty string")
    return value


def require_deactivation(result: dict) -> None:
    if set(result) - {"outcome", "reason"} or result.get("outcome") not in (
            "deactivated", "still-running", "nothing-to-deactivate", "unavailable"):
        raise ProtocolError("invalid plugin/deactivate result")
    if "reason" in result:
        reason = result["reason"]
        if (not isinstance(reason, dict) or set(reason) != {"code", "message"}
                or not all(isinstance(value, str) for value in reason.values())):
            raise ProtocolError("invalid plugin/deactivate reason")


def require_catalog_metadata(catalog: dict) -> None:
    reason = catalog.get("reason")
    if reason is None:
        return
    if not isinstance(reason, dict):
        raise ProtocolError("catalog.reason must be an object")
    code = require_string(reason.get("code"), "catalog.reason.code")
    require_string(reason.get("message"), "catalog.reason.message")
    if code == "catalog-scan-incomplete":
        if catalog.get("support") not in {"supported", "unverified"}:
            raise ProtocolError("incomplete catalog support must be supported or unverified")
        if "refreshedAt" in catalog:
            raise ProtocolError("incomplete catalog must omit refreshedAt")


MAX_LEDS = 65536
DRIVER_CAPABILITIES = {"driver.devices", "driver.frames", "driver.status"}


def driver_id(value: object) -> str:
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9._:-]{1,64}", value):
        raise ProtocolError("invalid driver ID")
    return value


def inventory(result: dict, version: str = "1.8") -> list:
    devices = result.get("devices")
    if set(result) != {"devices"} or not isinstance(devices, list) or len(devices) > 64:
        raise ProtocolError("invalid driver inventory")
    ids, physical = set(), set()
    for device in devices:
        if not isinstance(device, dict) or set(device) != {"deviceId", "physicalId", "displayName", "online", "zones"}:
            raise ProtocolError("invalid driver device")
        key = driver_id(device["deviceId"])
        hardware = require_string(device["physicalId"], "physicalId")
        if (key in ids or hardware in physical or len(hardware) > 128 or not re.fullmatch(
                r"mac:[0-9a-f]{12}|(?!mac:)[a-z][a-z0-9-]*:[a-z0-9._-]+", hardware)):
            raise ProtocolError("duplicate or invalid driver identity")
        ids.add(key)
        physical.add(hardware)
        zones = device["zones"]
        if (len(require_string(device["displayName"], "displayName")) > 128
                or not isinstance(device["online"], bool) or not isinstance(zones, list) or not 1 <= len(zones) <= 64):
            raise ProtocolError("invalid driver device metadata")
        seen = set()
        total = 0
        for zone in zones:
            if not isinstance(zone, dict) or set(zone) - {"leds"} != {"zoneId", "ledCount"}:
                raise ProtocolError("invalid driver zone")
            name = driver_id(zone["zoneId"])
            count = zone["ledCount"]
            if name in seen or type(count) is not int or count < 1 or total + count > MAX_LEDS:
                raise ProtocolError("duplicate zone or invalid LED count")
            if "leds" in zone:
                leds = zone["leds"]
                if version not in ("1.6", "1.7", "1.8") or not isinstance(leds, list) or len(leds) != count:
                    raise ProtocolError("invalid LED list")
                ids = set()
                for led in leds:
                    if (not isinstance(led, dict) or set(led) - {"label"} != {"id", "x", "y"}
                            or not isinstance(led.get("label", ""), str) or len(led.get("label", "")) > 128
                            or driver_id(led["id"]) in ids
                            or any(type(v) not in (int, float) or not 0 <= v <= 1 for v in (led["x"], led["y"]))):
                        raise ProtocolError("invalid LED metadata")
                    ids.add(led["id"])
            seen.add(name)
            total += count
    return devices


def require_outcomes(result: dict, targets: list[str], allowed: set[str]) -> None:
    outcomes = result.get("outcomes")
    if set(result) != {"outcomes"} or not isinstance(outcomes, list) or len(outcomes) != len(targets):
        raise ProtocolError("missing driver outcomes")
    remaining = set(targets)
    for entry in outcomes:
        if (not isinstance(entry, dict) or set(entry) != {"deviceId", "outcome"}
                or driver_id(entry["deviceId"]) not in remaining
                or require_string(entry["outcome"], "outcome") not in allowed):
            raise ProtocolError("invalid driver outcome")
        remaining.remove(entry["deviceId"])


def probe_driver(session: Session, next_id: int, frames: bool, version: str) -> int:
    devices = inventory(session.call(next_id, "driver/devices/list", {}), version)
    next_id += 1
    if not frames:
        return next_id
    sequence = 1
    if devices:
        first = devices[0]
        zone_id = first["zones"][0]["zoneId"]
        bad_buffers = (["!!!!"], ["AA=="], ["AAAA" * (MAX_LEDS + 1)], ["AAAA" * MAX_LEDS, "AAAA"])
        for buffers in bad_buffers:
            zones = [{"zoneId": zone_id, "rgb": buffers[0]}]
            if len(buffers) == 2:
                zones.append({"zoneId": "b" if zone_id == "a" else "a", "rgb": buffers[1]})
            session.call(next_id, "driver/frame", {
                "sequence": sequence, "devices": [{"deviceId": first["deviceId"], "zones": zones}]
            }, invalid=True)
            next_id += 1
            sequence += 1
    for device in devices:
        key = device["deviceId"]
        zones = [{"zoneId": z["zoneId"], "rgb": "AAAA" * z["ledCount"]} for z in device["zones"]]
        frame = {"sequence": sequence, "devices": [{"deviceId": key, "zones": zones}]}
        result = session.call(next_id, "driver/frame", frame)
        require_outcomes(result, [key], {"accepted"} if device["online"] else {"offline"})
        session.call(next_id + 1, "driver/frame", frame, invalid=True)
        released = session.call(next_id + 2, "driver/release", {"deviceIds": [key]})
        require_outcomes(released, [key], {"released", "nothing-to-release"})
        next_id += 3
        sequence += 1
    return next_id


def probe_preview(session: Session, version: str, support: str) -> None:
    if version not in ("1.7", "1.8"):
        raise ProtocolError("preview.devices requires 1.7")
    if support == "unsupported":
        return

    def notify(method, params):
        session._write({"jsonrpc": "2.0", "method": method, "params": params})

    device = {"deviceId": "demo/strip", "displayName": "Desk", "online": True,
              "zones": [{"zoneId": "zone-0", "ledCount": 1}]}
    drivers = [{"driverId": "demo", "displayName": "Demo", "status": "running", "devices": [device]}]
    data = json.dumps(drivers).encode()
    for index, chunk in enumerate((data[:17], data[17:])):
        notify("preview/inventory", {"index": index, "last": index == 1, "data": base64.b64encode(chunk).decode()})
    notify("preview/frame", {"deviceId": "demo/strip", "zones": [{"zoneId": "zone-0", "rgb": "AQID"}]})
    notify("preview/frame", {"deviceId": "demo/strip", "zones": []})
    notify("preview/inventory", {"index": 0, "last": True, "data": "W10="})


def run(plugin_id: str, timeout: float, command: list[str], contract: str = "1.8",
        selected: list[str] | None = None) -> None:
    if selected is not None and (contract != "1.8" or not 1 <= len(selected) <= 512
                                 or len(set(selected)) != len(selected)
                                 or any(not re.fullmatch("[a-z0-9][a-z0-9-]{0,63}", key) for key in selected)):
        raise ProtocolError("Invalid selectedDeviceIds")
    session = Session(command, timeout)
    try:
        initialized = session.call(1, "initialize", {
            "contractVersion": contract,
            **({"selectedDeviceIds": selected} if selected else {}),
            "host": {"name": "FocusRGB Conformance", "version": "1.0.0"},
        })
        if require_string(initialized.get("pluginId"), "initialize.pluginId") != plugin_id:
            raise ProtocolError("initialize.pluginId did not match the expected plugin ID")
        version = initialized.get("contractVersion")
        if version not in ("1.0", "1.1", "1.2", "1.4", "1.5", "1.6", "1.7", "1.8") or version > contract:
            raise ProtocolError("unsupported initialize.contractVersion")
        require_string(initialized.get("pluginVersion"), "initialize.pluginVersion")
        capabilities = initialized.get("capabilities")
        if not isinstance(capabilities, list):
            raise ProtocolError("initialize.capabilities must be an array")
        support_by_id = {}
        for capability in capabilities:
            if not isinstance(capability, dict):
                raise ProtocolError("each capability must be an object")
            capability_id = require_string(capability.get("id"), "capability.id")
            support = require_string(capability.get("support"), f"capability {capability_id}.support")
            if support not in SUPPORT:
                raise ProtocolError(f"capability {capability_id} has invalid support {support!r}")
            if capability_id in support_by_id:
                raise ProtocolError(f"capability {capability_id} was reported more than once")
            support_by_id[capability_id] = support

        sdk = initialized.get("sdk")
        if sdk is not None:
            if not isinstance(sdk, dict) or set(sdk) != {"name", "language", "version"}:
                raise ProtocolError("initialize.sdk must contain only name, language, and version")
            require_string(sdk.get("name"), "initialize.sdk.name")
            require_string(sdk.get("language"), "initialize.sdk.language")
            sdk_version = require_string(sdk.get("version"), "initialize.sdk.version")
            if re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", sdk_version) is None:
                raise ProtocolError("initialize.sdk.version must use major.minor.patch")

        drivers = DRIVER_CAPABILITIES.intersection(support_by_id)
        if selected and (not drivers or version != "1.8"):
            raise ProtocolError("Selection requires a 1.8 driver")
        if drivers and version not in ("1.5", "1.6", "1.7", "1.8"):
            raise ProtocolError("driver capabilities require 1.5 or later")
        enabled = {name for name in drivers if support_by_id[name] != "unsupported"}
        if enabled and "driver.devices" not in enabled:
            raise ProtocolError("driver capabilities require driver.devices")
        session.driver_status = "driver.status" in enabled

        if "preview.devices" in support_by_id:
            probe_preview(session, version, support_by_id["preview.devices"])

        status = session.call(2, "status/get", {})
        require_string(status.get("availability"), "status.availability")

        next_id = 3
        if enabled:
            next_id = probe_driver(session, next_id, "driver.frames" in enabled, version)
        catalog = {"support": "unsupported", "items": []}
        if not drivers or support_by_id.get("provider.effect.select") in {"supported", "unverified"}:
            catalog = session.call(next_id, "catalog/list", {"kind": "effect"})
            next_id += 1
        require_catalog_metadata(catalog)
        catalog_support = require_string(catalog.get("support"), "catalog.support")
        if catalog_support not in SUPPORT or not isinstance(catalog.get("items"), list):
            raise ProtocolError("catalog result has invalid support or items")

        if support_by_id.get("game.catalog") in {"supported", "unverified"}:
            games = session.call(next_id, "catalog/list", {"kind": "game"})
            require_catalog_metadata(games)
            next_id += 1
            game_support = require_string(games.get("support"), "game catalog.support")
            game_items = games.get("items")
            if game_support not in SUPPORT or not isinstance(game_items, list):
                raise ProtocolError("game catalog result has invalid support or items")
            for index, item in enumerate(game_items):
                if not isinstance(item, dict):
                    raise ProtocolError(f"game catalog item {index} must be an object")
                require_string(item.get("resourceId"), f"game catalog item {index}.resourceId")
                require_string(item.get("displayName"), f"game catalog item {index}.displayName")
                if not isinstance(item.get("available"), bool):
                    raise ProtocolError(f"game catalog item {index}.available must be a boolean")
                game = item.get("game")
                if not isinstance(game, dict) or set(game) != {"executables"}:
                    raise ProtocolError(f"game catalog item {index}.game must contain only executables")
                executables = game.get("executables")
                if not isinstance(executables, list):
                    raise ProtocolError(f"game catalog item {index}.game.executables must be an array")
                checked = []
                for executable in executables:
                    name = require_string(executable, f"game catalog item {index}.game.executables[]")
                    if "/" in name or "\\" in name:
                        raise ProtocolError("game catalog executables must be file names, not paths")
                    checked.append(name)
                if len(checked) != len(set(checked)):
                    raise ProtocolError("game catalog executables must be unique")

        can_deactivate = version in ("1.4", "1.5", "1.6", "1.7", "1.8") and support_by_id.get("plugin.deactivate") in {"supported", "unverified"}
        items = catalog["items"]
        can_apply = support_by_id.get("provider.effect.select") in {"supported", "unverified"}
        if catalog_support == "supported" and items and can_apply:
            item = items[0]
            if not isinstance(item, dict):
                raise ProtocolError("catalog item must be an object")
            effect = {
                "resourceId": require_string(item.get("resourceId"), "catalog item.resourceId"),
                "displayName": require_string(item.get("displayName"), "catalog item.displayName"),
            }
            applied = session.call(next_id, "binding/apply", {
                "profile": "conformance",
                "bindingId": "main",
                "renderingAuthority": "provider",
                "deviceScope": {"kind": "provider-managed"},
                "effect": effect,
            })
            require_string(applied.get("outcome"), "binding/apply.outcome")
            next_id += 1
            released = session.call(next_id, "binding/release", {
                "profile": "conformance",
                "bindingId": "main",
            })
            release = require_string(released.get("outcome"), "binding/release.outcome")
            if can_deactivate and release not in ("released", "nothing-to-release"):
                raise ProtocolError("binding/release must succeed before plugin/deactivate")
            next_id += 1

        if can_deactivate:
            require_deactivation(session.call(next_id, "plugin/deactivate", {}))
            next_id += 1

        session.call(next_id, "shutdown", {})
        try:
            exit_code = session.process.wait(timeout=1)
        except subprocess.TimeoutExpired as exception:
            raise ProtocolError("plugin did not exit after shutdown") from exception
        if exit_code != 0:
            raise ProtocolError(f"plugin exited with code {exit_code}")
    finally:
        session.close()


def main() -> int:
    parser = argparse.ArgumentParser(description="Run the FocusRGB plugin protocol 1.8 conformance probe.")
    parser.add_argument("--device", action="append", help="Selected model ID (repeatable)")
    parser.add_argument("--plugin-id", required=True)
    parser.add_argument("--contract", choices=["1.5", "1.6", "1.7", "1.8"], default="1.8")
    parser.add_argument("--timeout", type=float, default=5)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    arguments = parser.parse_args()
    command = arguments.command[1:] if arguments.command[:1] == ["--"] else arguments.command
    if not command:
        parser.error("a plugin command is required after --")
    try:
        run(arguments.plugin_id, arguments.timeout, command, arguments.contract, arguments.device)
    except (OSError, ProtocolError) as exception:
        print(f"Conformance failed: {exception}", file=sys.stderr)
        return 1
    print(f"Conformance passed for {arguments.plugin_id}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
