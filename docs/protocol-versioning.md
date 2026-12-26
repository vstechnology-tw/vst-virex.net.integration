# Version

For 2.4.0, use [release acceptance](candidate-acceptance.md) and the `samples/csharp-sdk-24` for REST commands/queries, exact-name TCP subscriptions, live/explicit result sources and two-stage recovery. Earlier version notes below describe historical capabilities; old SDK/wire compatibility is not a required 2.4.0 gate.

Use semantic versioning for public package and protocol changes.

| Version | Meaning |
| --- | --- |
| `1.0.0` | Initial public integration contract. |
| `1.1.0` | Additive fields, endpoints, topics, or events. |
| `2.0.0` | Breaking data content, route, topic, or behavior changes. |

## Version rules

- Minor versions do not remove or rename public JSON fields.
- Minor versions may add additive fields.
- Breaking changes require a major version.
- The simulator, SDK, documentation, and contract tests must be synchronized.
- [Payload Reference](payloads.md) must be aligned with the public payload models, routes, topics, and event structures.

## Version 2.3.0

Adds public recipe/result queries, per-start inspectionMode, opt-in Local/Remote source policy, and correlated captureReady/captureCompleted events. The simulator window exposes these operations, keeps omission/default behavior, and joins its owned runs on close. Version 2.4.0 supports .NET 10 only: Contracts/Client target net10.0 and the Simulator targets net10.0-windows. .NET Framework, .NET Standard and .NET 8 consumers must stay on an earlier release or move to .NET 10.

## Published release notes

These entries summarize the releases published for customers. Each heading links to the corresponding GitHub Release.

### [v2.2.2](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.2.2) — 2026-08-25

- Publishes the recovery work prepared under the unpublished 2.2.1 candidate as 2.2.2 after the public version remained at 2.1.1.
- Adds one additive recovery envelope for `statusChanged`, `errorChanged`, and `commandRejected`, including retryable Deinitialize guidance, stable error codes, timestamps, source, phase, and sanitized details.
- Serializes concurrent simulator recovery transitions and preserves `imageGrabbed`, `captureId`, and persisted simulator artifacts.
- Includes the current simulator ZIP builds, four localized documentation PDFs, and Mermaid rendering fixes.
### [v2.1.1](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.1.1) — 2026-08-17

- Adds the public `imageGrabbed` event across REST-compatible event models, TCP, MQTT, the C# SDK, and the simulator.
- Adds stable `captureId` correlation between `imageGrabbed` and the later `resultCreated` event.
- The simulator provides test image, preview, and result files through the paths in `resultCreated`.
- Updates simulator diagnostics, transport examples, and customer documentation.

### [v2.1.0](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.1.0) — 2026-07-01

- Completes command and query parity across RESTful API, TCP Socket, and MQTT.
- Adds MQTT command/response support for status, error, ProductInfo, lifecycle commands, and result queries.
- Adds TCP query frames for status, error, ProductInfo, and results.
- Aligns the C#, Python, and C++ samples to the same 13-step integration flow.
- Publishes Contracts and Client packages plus simulator downloads for .NET Framework 4.8, .NET 8, and .NET 10.

### [v2.0.3.1](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.0.3.1) — 2026-06-30

- Simulator-only release.
- Documents and implements TCP initialize and deinitialize commands.
- Changes simulator result image output and public documentation from `.tiff` to `.bmp`.
- Updates installation documentation and OpenAPI metadata.

### [v2.0.3](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.0.3) — 2026-06-28

- Republishes packages and simulator downloads from the latest main commit.
- Includes the ProductInfo contract updates in the published packages and simulator.

### [v2.0.2](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.0.2) — 2026-06-27

- Replaces the public `WaferInfo` contract with `ProductInfo`.
- Adds the ProductInfo-based lifecycle behavior to the simulator.
- Updates RESTful API, TCP, MQTT, samples, and multilingual documentation.

### [v2.0.1](https://github.com/vstechnology-tw/vst-virex.net.integration/releases/tag/v2.0.1) — 2026-06-23

- Publishes the initial 2.0 public integration contract and simulator distributions.
- Migrates documentation to MkDocs Material with English, Traditional Chinese, Japanese, and Korean versions.
- Clarifies Result Summary versus REST result-query payloads.
- Updates result paths and payload fields, MQTT defaults, OpenAPI/Scalar validation, and TCP framing behavior.

## Historical tags without a GitHub Release page

`v1.0.0` and `v1.0.1` exist as repository tags, but GitHub has no published Release pages or release-note records for them. The first published GitHub Release is `v2.0.1`.