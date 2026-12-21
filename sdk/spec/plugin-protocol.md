# FocusRGB plugin protocol 1.8 and optional package settings extension

Hosts accept 1.0, 1.1, 1.2, 1.4, 1.5, 1.6, 1.7 and 1.8. Protocol 1.3 is withdrawn and must be rejected. The package settings extension below is host-only.

This document is the normative, language-neutral contract between the FocusRGB host and a
plugin process. The JSON schemas beside this document are normative machine-readable
constraints. The host's matching hand-written model is internal to its non-packable Core
assembly under `FocusRgb.Core.Protocol`. Official language SDKs are maintained and published
from [`FocusRGB-SDK`](https://github.com/FocusRGB/FocusRGB-SDK); they pin an
immutable protocol tag and do not define the wire contract.

## Transport

- The host starts one child process per plugin package. A `.dll` entry point is started with
  `dotnet`; any other entry point is started directly.
- Standard input and output carry UTF-8 JSON-RPC 2.0. Each message occupies exactly one line and
  is terminated by `LF`; senders may emit `CRLF`. A message must not exceed 1 MiB before the line
  terminator.
- Standard output is protocol-only. Human-readable logs and exception details go to standard
  error. The host may retain only a bounded number of log lines.
- Request IDs are signed 64-bit integers. Calls may be concurrent and responses may arrive out
  of order. A response must echo its request ID.
- EOF or process exit ends the session. The host fails pending calls as `plugin-exited`, clears
  that dead process's logical authority claim, and may restart only that plugin.

## Lifecycle and time limits

The first request is `initialize`. No other request is valid until it succeeds. The manifest ID,
handshake plugin ID, and compatible contract version must match. The host then uses `status/get`,
`catalog/list`, `binding/apply`, `binding/release`, `plugin/deactivate`, and driver requests only when the declared capabilities allow
them. `shutdown` is the final request.

| Operation | Host limit | Cancellation and exit behavior |
|---|---:|---|
| `initialize` | 10 seconds | Failure or timeout rejects startup and terminates the child. |
| `status/get` | 5 seconds | Timeout marks the plugin unhealthy. |
| `catalog/list` | 5 seconds | Timeout returns no guessed catalog and marks the plugin unhealthy. |
| `binding/apply` | 5 seconds | Timeout is not proof that output was unchanged; recovery must re-query status before retrying. |
| `binding/release` | 5 seconds | Timeout leaves ownership unresolved and blocks transfer to another writer. |
| `plugin/deactivate` | 5 seconds | Cancel on timeout and continue the switch after any required release. |
| `driver/devices/list` | 5 seconds | Cancel and mark inventory stale. Do not start new output from stale data. |
| `driver/frame` | 500 ms | Cancel, immediately isolate this driver and discard queued frames. |
| `driver/release` | 5 seconds | Cancel and block transfer of unresolved devices. |
| `shutdown` | 5 seconds, then 500 ms exit grace | The host kills a child that does not exit after the bounded shutdown. |

When a host stops waiting for a written request, it sends the `$/cancel` notification with that
request ID. A plugin should cancel the associated operation and return JSON-RPC error `-32800`.
Cancellation is best effort: the host still treats a timed-out mutating call as uncertain. Host
shutdown or process exit cancels all pending plugin operations.

## Requests and notifications

Every request has `jsonrpc: "2.0"`, an integer `id`, a method, and an object `params`. Every
successful response has the same `id` and a `result`; every failed response has `error.code` and
`error.message` instead.

### `initialize`

The host offers the supported version declared in the manifest, including 1.5 for existing 1.5 packages.
Parameters contain `contractVersion` and `host { name, version }`. The result contains
`pluginId`, `pluginVersion`, the negotiated `contractVersion`, and `capabilities[]`. Each
capability has a stable `id`, one `support` value, and an optional `reason`.

The result may include `sdk { name, language, version }`. When present, all three fields are
required strings and `version` uses `major.minor.patch`. Known `language` values are `dotnet`,
`node`, and `python`, but the field is intentionally not an enum so another language needs no
contract change. SDK identity is compatibility and diagnostic metadata only: it is not proof of
origin, not a trust boundary, and the host never accepts or rejects a plugin based on its values.

### `status/get`

Parameters are empty. The result contains `availability`, an optional `reason`, and an optional
`current`. The current value contains optional effect and layout resource references. A
resource reference contains an opaque provider `resourceId` when known and a required
`displayName`.

### `catalog/list`

Parameters contain `kind`, currently `effect`, `layout`, or `game`. The result contains `support`, an
optional `refreshedAt`, `items[]`, and an optional `reason`. Each item has a stable `resourceId`,
`displayName`, `available`, and an optional reason. Unsupported enumeration returns
`support: "unsupported"`; it must not fabricate items.

Game catalog items also contain `game { executables[] }`. Each executable is a non-empty file
name, not a path, and is unique within the item; Windows providers use names including the
`.exe` suffix. An empty list is valid when a provider knows the game but cannot identify its
processes. Game identity is the `(pluginId, resourceId)` pair; display names are not identifiers.
The host calls `catalog/list` with `kind: "game"` only after `initialize` reports the
`game.catalog` capability as `supported` or `unverified`. An absent or `unsupported` capability
means the host must not make the call.

For a game catalog, an absent `refreshedAt` means completeness is unknown: the host MUST merge
reported entries by launcher/resource ID with existing cached games and MUST NOT remove unreported
games. Only a complete catalog with a fresh timestamp can reconcile removals. The reserved reason
code `catalog-scan-incomplete` explicitly identifies an in-progress/partial scan; its result MUST
use `supported` or `unverified`, omit `refreshedAt`, and include a nonempty readable reason message.
The host MUST surface that message in the Games UI and retain unreported games even if a malformed
sender includes a timestamp with this reason. Partial catalogs may be empty. Later requests can
return a completed catalog. Unknown reason codes remain extensible; neither resource IDs nor
gameplay semantics are inferred from reason text.

### `binding/apply`

Parameters contain the profile ID, binding ID, rendering authority, device scope, optional
effect, and optional layout. Omitting layout means retain the provider's current layout. The
result contains `outcome`, an optional reason, and the actual observable selection when known.

### `binding/release`

Parameters contain the profile ID and binding ID. The result contains `outcome`. Success means
the plugin has removed changes owned by that binding; it does not by itself prove that another
physical writer may safely acquire a device.

### `plugin/deactivate`

Parameters are empty. Any plugin negotiating 1.4, 1.5, 1.6, 1.7 or 1.8 can declare `plugin.deactivate` with
`supported` or `unverified` support. Otherwise the host skips the request. The plugin
controls its own deactivation sequence and remains available for future requests.

When switching to another plugin (even for disjoint device scopes) or explicitly leaving
external output, the host calls the outgoing plugin before applying the next binding.
Any required `binding/release` must succeed first. Deactivation cannot establish release.
Same-plugin changes and shutdown do not trigger this request.

The result contains exactly one `outcome` and an optional `reason` with string `code` and
`message`. All outcomes allow switching to continue.

| Outcome | Meaning |
|---|---|
| `deactivated` | Deactivation completed. |
| `nothing-to-deactivate` | No action was needed. |
| `still-running` | The external application remains open. The host asks the user to close it in a passive notification with the plugin display name and sanitized optional message. |
| `unavailable` | The plugin could not perform deactivation. The host records a diagnostic, as for a timeout or RPC error. |

### Driver model selection (1.8)

A 1.8 manifest with the driver role MAY declare 1 to 512 models in `devices`.
Each requires a unique `id` following the plugin ID rules (64 characters maximum)
and a nonblank `displayName` (128 characters maximum). Optional `type` is a nonblank
category of up to 64 characters. Neither label may contain Unicode control or format characters.

Optional `files` lists existing exclusive ZIP files using relative slash-separated paths
of at most 260 characters. Absolute paths, empty or dot segments, unsafe Windows names,
duplicate ownership (case insensitive), the manifest, entry point, configuration schema,
settings and defaults are forbidden. The root path `focusrgb-selection.json` is reserved
for the host in every package. The host verifies the complete package before staging
shared files and the selected models' files. Unlisted files are shared.

For such manifests `initialize` parameters MUST include `selectedDeviceIds`, a nonempty
array of distinct declared model IDs. The driver MUST reject missing or invalid selections
and limit probing, activation and inventory to selected models. Model IDs identify supported
models independently of physical device instances. Hosts MUST omit this parameter for all
other packages. Changing selection requires reinstall and a new session.

### Read-only device previews (1.7)

Only an `output` plugin on 1.7 or 1.8 may declare `preview.devices` in `initialize`. Support must be
`supported`, `unverified` or `unsupported`. The first two enable these host-to-plugin notifications
(no ID or response). They grant no control or rendering authority. The host excludes the
recipient itself. A preview must never register mirrored devices as its own.

#### `preview/inventory`

After initialization and on inventory, installation, status or session changes, the host
sends a complete replacement, possibly empty. Each part has parameters like
`{"index":0,"last":true,"data":"W10="}` (empty inventory). Start at index zero and increment
by one. Decode each data field separately from standard base64 (at most 768000 decoded bytes
per part), concatenate in order, then parse the UTF-8 JSON array defined by schema
`previewInventory`. This also handles a single large zone. No preview frames interleave parts.
Discard incomplete sequences on a gap, new index zero or disconnect. On the last part,
atomically replace all devices and clear old pixels. The host replays current accepted frames.

Each installed driver supplies `driverId`, `displayName`, `status` and `devices`. Disabled
(`disabled`) and missing or invalid runtime inventories (`unavailable`) have empty devices.
A healthy driver is `running` or `blocked` pending approval. Each device supplies an opaque
driver-qualified `deviceId` (`driverId/localAlias`), `displayName`, `online` and ordered `zones`
with the same geometry constraints as driver inventory. Aliases may change after removal
or restart. Physical IDs and MAC addresses are private. Zone and LED IDs are local aliases.
Without coordinates, use the LED count and wire order for a linear fallback.

#### `preview/frame`

Parameters contain one qualified `deviceId` and `zones` in driver frame format, e.g.
`{"deviceId":"demo/strip","zones":[{"zoneId":"zone-0","rgb":"AQID"}]}`.
Only accepted RGB24 bytes are mirrored, including explicit black clears. Zone IDs must
match the current inventory and byte counts must equal three times each LED count.
An empty zones array clears the device on release. Frames are best effort and may be
superseded per device. Discard state on disconnect and ignore unknown or offline devices.

### LED drivers (1.5)

Only a plugin with manifest role `driver` or `output` negotiating 1.5 or later may declare the following capabilities.
Invoke only capabilities reported as `supported` or `unverified`. Both `driver.frames` and
`driver.status` require usable `driver.devices`. The host renders and coordinates output.
Drivers write only requested pixels and must never start or resume output autonomously.

#### `driver/devices/list` (`driver.devices`)

Empty parameters request a complete snapshot. Example result:

```json
{"devices":[{"deviceId":"strip","physicalId":"mac:001122aabbcc","displayName":"Desk","online":true,"zones":[{"zoneId":"main","ledCount":2}]}]}
```

Return 0 to 64 devices with distinct stable driver-local IDs and distinct physical IDs.
Each has a 1 to 128 character display name and 1 to 64 ordered zones with distinct stable
device-local IDs. Device and zone IDs are 1 to 64 ASCII letters, digits or characters from
`._:-`. Each zone has 1 to 65,536 LEDs in physical index order, at most 65,536 per device.
Keep IDs stable across reconnects and address changes. Report known offline devices as offline.

From 1.6 a zone may include `"leds":[{"id":"a","label":"A","x":0.2,"y":0.5},{"id":"b","x":1,"y":0}]`.
Supply exactly `ledCount` entries in physical RGB24 order. IDs follow the zone ID syntax and
must be stable and unique within the zone. Coordinates are finite numbers in [0,1] relative
to the local top left, increasing right and down. Labels are optional display strings of at most
128 Unicode code points.
Validate counts and IDs in code and keep the complete inventory response within 1 MiB.
The host checks saved IDs, order and positions against inventory before routing. Labels
do not affect routing. For an active device the host sends black for previously controlled
zones omitted from the layout or excluded. Release the device when no targets remain.

Use the same canonical hardware identity across drivers, never a name or network address.
`physicalId` is a lowercase namespace, colon and hardware identifier (at most 128 ASCII
characters total, see schema). For MAC-based devices use `mac:` and twelve lowercase hex
digits without separators. The host grants one writer per physical ID across all zones
and drivers. Block ambiguous claims and never automatically transfer a conflicting claim.

#### `driver/frame` (`driver.frames`)

Example parameters:

```json
{"sequence":1,"devices":[{"deviceId":"strip","zones":[{"zoneId":"main","rgb":"/wAAAP8A"}]}]}
```

Example result:

```json
{"outcomes":[{"deviceId":"strip","outcome":"accepted"}]}
```

Use a strictly increasing session sequence from 1 through 9007199254740991. Send 1 to 64
distinct devices, each with 1 to 64 distinct zones. Each buffer is standard Base64 of
exactly three bytes per reported LED (R, G, B in physical order, no whitespace or padding).
Reject malformed parameters, duplicate targets, stale sequences and aggregate counts over
65,536 LEDs with `-32602` before writing. The maximum pixel data encodes to 262,144 ASCII
characters. Check the entire UTF-8 envelope against the 1 MiB transport limit independently.
Split larger batches at device boundaries with fresh sequences. Validate totals, identity
uniqueness, inventory matches and byte lengths in code in addition to schema validation.

Return exactly one outcome per requested device. Use `accepted` for accepted work (no
guarantee of hardware delivery), `offline` for unreachable devices, `rejected` for unknown
targets or changed zone geometry, and `unavailable` for other failures. Isolate slow or
offline devices within the driver. The host permits one outstanding frame per driver,
replacing pending work with the latest frame without delaying other drivers. Ignore late
results after timeout or session change. Recovered drivers require explicit user approval
before resuming output.

#### `driver/release` (`driver.frames`)

Send `{"deviceIds":["strip"]}` with 1 to 64 distinct device IDs. Stop submitting frames
and discard pending work for those devices before release. The driver must prevent earlier
work from writing after acknowledgement. Return the same per-device outcomes array using
`released`, `nothing-to-release` or `unavailable`. Only the first two confirm release.
Do not transfer unresolved ownership on an error, missing acknowledgement or timeout.

Require device-side realtime expiry about two seconds after the last frame, even on host
hang, crash, shutdown or release. Never refresh stale frames on a timer in the driver.
The device must return to its own normal state without a cleanup message.

Exception from 1.6 only for hardware lacking firmware direct-mode expiry (for example
USB HID peripherals). The driver must use a watchdog to restore normal device mode
when frames stop, also restore it on `driver/release`, and acknowledge release only
on success. Document recovery steps and the hardware limitation that a driver crash
can leave the last colors held until recovery or reset.

### `shutdown`

Parameters are empty and the result is an empty object. The plugin stops accepting work, cleans
up app-owned temporary state where possible, writes the response, and exits.

### Notifications

- `status/changed` has empty parameters and tells the host to call `status/get`; it carries no
  authoritative state itself.
- `driver/statusChanged` (1.5, `driver.status`) has empty parameters. The driver sends it
  when inventory or online state changes. The host refreshes via `driver/devices/list`.
- `$/cancel` contains `{ "id": number }` and is sent by the host for an abandoned request.

## Support, outcomes, and reasons

Capability and catalog support is exactly `supported`, `unverified`, or `unsupported`.
`unverified` means the implementation exists but visible or environmental acceptance has not
been established. It must not be presented as verified success.

Binding outcomes currently use `applied`, `released`, `nothing-to-release`, `rejected`, `unavailable`, `unsupported`,
or `unverified` as appropriate to the operation. A `reason` contains a stable machine `code` and
an actionable human `message`. Established host codes include `contract-incompatible`,
`plugin-absent`, `plugin-exited`, `plugin-incompatible`, `timeout`, `request-cancelled`, and
`malformed-response`. Plugins use specific reason codes such as `capability-unsupported` rather
than relying on prose matching.

The plugin SDK uses standard JSON-RPC errors: `-32700` parse error, `-32600` invalid request,
`-32601` unknown method, `-32602` invalid parameters, `-32603` internal error, and `-32800`
request cancelled. Exception details go to standard error, not the JSON-RPC error message.

## Manifest and package

The package root contains `focusrgb-plugin.json`, validated by
[`plugin-manifest.schema.json`](plugin-manifest.schema.json). Schema version 1 requires:

- `id`: lowercase letters, digits, and hyphens, at most 64 characters;
- semantic `version` with three numeric parts and `contractVersion` with two numeric parts;
- an entry point contained inside the package;
- optional `runtime`, introduced in contract 1.1, set to `node` or `python` for a module launched
  by the matching named runner; a manifest with `runtime` must declare `contractVersion` 1.1 or later;
- unique supported operating systems, architectures, roles, and declared resources;
- a non-empty SPDX license expression; and
- optional absolute HTTP(S) `source`.

The host rejects path traversal, a missing entry point, an unsupported platform or architecture,
an unexpected plugin ID, and an incompatible contract major before launching code. Plugins run
with the user's permissions and therefore require explicit installation and enablement.

Runner plugins use the runner named `focusrgb-node-runner` or `focusrgb-python-runner`. The host
fails before launch when the matching runtime or runner is absent. On Windows it launches Node
without a command shell as `node.exe <runner.js> <entryPoint>`; the runner module is either
bundled at `runners/node/focusrgb-node-runner.js` or installed by npm at
`node_modules/@focusrgb/plugin-sdk/dist/focusrgb-node-runner.js` beside its PATH shim. Python and
non-Windows runner executables are resolved first from the bundled `runners` directory and then
from `PATH`. The Node runner supports Node.js 22 or later; the Python runner supports Python 3.11
or later. `entryPoint` remains a package-relative module path.
Node runner entry points end in `.js`, `.mjs`, or `.cjs`; Python runner entry points end in `.py`.
Direct executable packages omit `runtime`, including the no-SDK Python conformance example.

Only manifests declaring contract 1.8 may include `displayName`. It must be a nonblank string
of 1 to 128 Unicode scalar values without control (Cc) or format (Cf) characters. The host
uses this name for display, including preview inventory. Without it, the host uses the
built-in Steam or SignalRGB label when available and otherwise the package ID. Routing and
persistence always use `id`.

For official discovery, a plugin repository uses the `focusrgb-plugin` topic and publishes one
stable GitHub release containing exactly one package ZIP, the identical root
`focusrgb-plugin.json`, and `SHA256SUMS` entries for both assets. The standalone manifest lets the
app show identity, compatibility, and resources before download; installation succeeds only when
its SHA-256 exactly matches the manifest inside the verified ZIP.

The manifest resource vocabulary is `process.read`, `process.start`, `filesystem.read`,
`filesystem.write`, `network.listen.loopback`, `network.lan` and `usb.hid`. Declare `usb.hid` for USB HID access (requires 1.6 or later). Both the `driver` role and
`network.lan` require contract 1.5 or later. Declare `network.lan` for local network discovery
and communication with LAN devices. Declare only access the plugin actually needs,
or use an empty array. New resource names require
a manifest-schema update before plugins may use them.

## Versioning and compatibility

Contract versions are `major.minor`; package versions are semantic `major.minor.patch`.

- A major contract change may remove or reinterpret wire behavior. The host rejects a different
  major with `contract-incompatible` before or during initialization.
- A minor contract change adds optional methods, fields, or capabilities. A plugin must negotiate
  a version it supports and must not require behavior newer than the host's offered minor.
- Contract 1.1 adds the optional manifest `runtime` field. Runner plugins must declare contract
  1.1 or later; direct executable plugins may continue to declare 1.0.
- Contract 1.2 adds the optional `game.catalog` capability and `game` catalog item metadata.
- Contract 1.4 adds optional `plugin.deactivate` support across plugin roles.
- Contract 1.5 adds optional LED driver operations and LAN access declarations.
- Contract 1.8 adds the optional manifest display name.
- Contract 1.7 adds read-only device previews.
- Contract 1.6 adds optional zone geometry, USB HID access declarations and the expiry exception.
- Patch releases change implementation or documentation without changing the wire contract.
- Stable 1.x fields and methods are not removed before 2.0. Deprecations remain supported for at
  least the rest of the current major and are documented before removal.
- Unknown optional capabilities are ignored. Required behavior is invoked only after capability
  negotiation, leaving room for game events and native frame output in later 1.x versions.

Schema `$id`s target `spec-v1.8.0`. Every released schema must resolve to its protocol release tag, using
`https://raw.githubusercontent.com/FocusRGB/FocusRGB/spec-vX.Y.Z/sdk/spec/<schema-name>`.

## Optional package settings host extension

This extension is introduced by FocusRGB#127. It describes the current desktop host's package
configuration behavior; it is not retroactively part of previously released immutable spec tags.
It adds no JSON-RPC method or manifest property. Older hosts ignore the additional package file.

A package opts in by including `focusrgb-settings.schema.json` beside `focusrgb-plugin.json`.
The JSON object has `schemaVersion: 1`, optional `description` (up to 512 characters), and
`fields` (1–64 objects). Unknown schema properties and duplicate field IDs are rejected. A field
declares:

- `id`: a unique ordinal identifier of 1–64 ASCII letters, digits or hyphens, starting with a
  lowercase letter or digit. CamelCase suffixes are supported for plugin-owned setting names
  such as `installRoot`; plugin/package IDs remain lowercase-only. This host extension accepts
  camelCase fields in newer hosts; older hosts may reject these optional package schemas;
- `displayName`: a nonempty string of at most 128 characters;
- optional `description`: at most 512 characters;
- `type`: `string`, `integer` (signed 64-bit), `number` (finite double), `boolean`, or `json`
  (an object or array);
- `default`: a value valid for that type;
- optional `readOnly` (boolean, default `false`) marks an informational field. Configure shows
  its valid `defaults.json` value or the package `default` when unavailable. The host ignores
  saved values for this field and omits it from `settings.json` on Save. Text is selectable
  and copyable. Checkboxes are disabled and folder editing actions are hidden.
- optional `format`: `directory` for a string folder picker, or `directory-list` for a `json`
  array containing only strings. This is an optional host UI hint: hosts may ignore unknown or
  missing formats and use the normal editor for the declared type. Values remain plain strings
  or JSON string arrays, with the same type and size validation. Known formats with incompatible
  types are rejected. Folder formats require no RPC changes;
- optional `minimum` and `maximum`: inclusive numeric bounds, with minimum no greater than maximum.

### Extended Configure controls (schema version 1)

These optional additions require a desktop host supporting protocol 1.8 or later. They do
not change RPC or require a new package contract. Earlier hosts can reject unknown properties
or show ordinary editors instead. Omit `layout` to show all fields in declaration order.

An optional `layout` array contains up to 128 nodes total across all levels. Reference every
field exactly once. A section can contain sections down to three levels, counting the outer
section as level one. Section titles have a 128-character limit. Optional descriptions and
info text have a 512-character limit. For example, with fields `enabled` and `brightness`:

```json
[
  { "type": "field", "id": "enabled" },
  { "type": "divider" },
  { "type": "section", "title": "Light", "description": "Output settings",
    "visibleWhen": { "field": "enabled", "equals": true },
    "items": [
      { "type": "info", "text": "Choose a level." },
      { "type": "field", "id": "brightness" }
    ] }
]
```

Fields, sections and device views may specify `visibleWhen` with a declared scalar field ID and exactly
one of `equals` or `notEquals`. Provide a value matching the referenced field type.
Self-references and cycles, including through enclosing sections, are invalid. Hidden
editors retain their values. Save validates and writes every writable field, even when
hidden. Reset restores effective defaults and reevaluates visibility.

A read-only `device-view` layout node has no field ID or saved value. For example:

```json
{ "type": "device-view", "title": "Keys", "description": "Click a key to pin its details.",
  "selectedDevice": "desk-1", "visibleWhen": { "field": "layout", "equals": "iso" },
  "image": "models/iso.webp", "inset": { "x": 0.05, "y": 0.1, "width": 0.9, "height": 0.8 },
  "ledsFile": "models/iso.json" }
```

All properties except `type` are optional. Title and description limits are 128 and 512
characters. On a section or device view, `selectedDevice` requires a matching installed
model selection (1 to 64 lowercase ASCII letters, digits or hyphens, starting with a
letter or digit). Without a match the host hides the whole subtree. Hidden views load
no assets. Changing a controlling field switches variants before Save and clears inspection.

Use slash-separated package-relative file paths without traversal or links. Images may be
PNG, JPEG or WebP up to 5 MiB, 4096 pixels per side and 16,000,000 pixels total.
The optional inset defines the LED rectangle within the fitted image or empty canvas.
Use finite normalized coordinates from the top left, with positive width and height
and the entire rectangle inside the unit square.

The map is a JSON object up to 1 MiB, for example
`{"zones":[{"zoneId":"keys","leds":[{"id":"a","x":0.2,"y":0.5,"label":"A"}]}]}`.
Use the driver zone and LED rules above, with counts derived from arrays and at most
4,096 LEDs per device. Hover to inspect label, ID, zone and zero-based physical index
in device order across zones. Click to pin. Without a map the host uses the inventory
snapshot from when settings opened, offering a selector for multiple devices and
showing at most the first 4,096 mapped LEDs. A missing or invalid declared map never
uses inventory instead. Visible views share limits of 32,000,000 image pixels and
8 MiB of map files per window. Asset errors appear locally and do not prevent Save.

- A string or integer field without a format may supply `options`, an array of 1 to 64
  objects such as `{"value":2,"label":"High"}`. Values must be distinct and match the
  field type and bounds. The optional label is limited to 128 characters and defaults to
  the value as text. Defaults and saved values must match an option.
- `format: "slider"` requires an integer or number field with finite minimum and maximum.
  Optional `step` must be positive and finite. Integers use whole steps (default 1).
  Numbers are continuous by default. Opening the editor preserves exact stored values.
- `format: "color"` requires a string with a hash and six RGB hex digits (`#RRGGBB`).
  The picker has no alpha channel. Read-only pickers, sliders and dropdowns are disabled.
- `format: "loopback-url"` requires a read-only string. Only an Open button is shown.
  It launches the default browser after a click and a second URL check. The URL must be
  well formed with literal `http://127.0.0.1:`, a decimal port from 1 to 65535, and
  optional path, query and fragment. Credentials, whitespace, controls and backslashes
  are forbidden. Empty or malformed URLs disable the button and leave other fields usable.

Schemas are limited to 256 KiB. String values are limited to 4096 characters and each serialized
value to 8192 characters. The host removes control and Unicode format characters from rendered
schema display text. It treats all field values as opaque plugin-owned configuration.

A plugin may atomically write optional `defaults.json` in `FOCUSRGB_PLUGIN_DATA_DIRECTORY` to
expose detected configuration defaults (for example, an installation folder). The file is a
field-ID/value object limited to 1 MiB, with the same per-field type, format and size validation
as saved settings. The host ignores invalid/unknown defaults with a notice, falling back to
package defaults. For writable fields, saved values (including empty strings) take precedence
over detected and package defaults. Reset restores the defaults shown when Configure opened.
Opening or cancelling Configure never writes `settings.json` or the package schema.
Defaults are read on demand; plugins should refresh them at startup and avoid concurrent writers.
For a directory editor with an empty saved string, the UI prefills a detected default as a draft
suggestion; the saved value changes only if the user saves the editor.

The host sets `FOCUSRGB_PLUGIN_DATA_DIRECTORY` to the plugin's absolute data directory, outside
the replaceable package folder (`%LOCALAPPDATA%/FocusRGB/plugin-data/<plugin-id>` on Windows).
The directory may not exist until the first save. `settings.json` in that directory contains a
JSON object keyed by field ID, limited to 1 MiB when loaded. These values do not belong in the
host application's settings document. Plugins read their configuration from this directory;
the environment variable is a location hint, not an access-control or trust boundary.

The host supplies defaults for missing fields, drops obsolete saved fields, and replaces invalid
saved values with defaults while displaying a notice. Recovery handles malformed or oversized
saved documents by copying the original to a
`.corrupt-<unique-id>` sibling and opening defaults with a notice. The original remains intact
until an explicit Save; Cancel leaves it unchanged. If the backup cannot be written, recovery
reports an error without replacing the original. Loading repairs only the editor; Save
validates and atomically replaces the settings file. Cancel preserves the existing file and
Reset changes only the editor until Save. A running plugin is stopped and restarted around a
configuration save; restart failure is reported separately from successful persistence.

## Conformance

Conformance does not require .NET. A conforming executable communicates only through the
transport above, validates initialization, implements every capability it reports, handles
cancellation and shutdown, keeps logs off standard output, and agrees with
[`plugin-protocol.schema.json`](plugin-protocol.schema.json).

Run the driver probe only with simulated devices. It sends black frames, deliberately invalid
requests and release calls. Use a fixture with at least one online target to exercise output.

The language-neutral runner checks the successful initialize, status, declared game catalog,
effect catalog, apply, release, negotiated deactivation, driver inventory, frames, release, and shutdown lifecycle. The repository's host and SDK tests separately cover package
reproducibility, an external package consumer, manifest and handshake incompatibility, malformed
and oversized messages, timeouts, cancellation, concurrent calls, process exit, stderr/stdout
separation, and shutdown. Schema/type drift tests fail when the normative schemas, method
constants, contract version, or hand-written C# property names, requiredness, and types diverge.
