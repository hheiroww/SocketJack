<div align="center">

<img src="https://raw.githubusercontent.com/hheiroww/SocketJack/master/SocketJack/SocketJackIcon.png?v=20261114-badge1" alt="SocketJack" width="128" />

# ⚡ SocketJack 2026

**Typed messages · Reliable UDP · HTTP & WebSockets · One-port protocol hosting**

[![NuGet](https://img.shields.io/nuget/v/SocketJack.svg?logo=nuget)](https://www.nuget.org/packages/SocketJack)
[![Downloads](https://img.shields.io/nuget/dt/SocketJack.svg)](https://www.nuget.org/packages/SocketJack)
[![Build & publish](https://github.com/hheiroww/SocketJack/actions/workflows/dotnet.yml/badge.svg)](https://github.com/hheiroww/SocketJack/actions/workflows/dotnet.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/hheiroww/SocketJack/blob/master/LICENSE)

**📦 [Install](#-install) · ✨ [What's new](#-whats-new-in-202612170) · 🧭 [Features](#-feature-explorer) · 📚 [Documentation](#-documentation)**

</div>

---

SocketJack is a .NET networking library for sending typed objects, hosting HTTP APIs, connecting browser clients, and routing peers. It supplies framing, serialization, segmentation, compression, callbacks, and connection metadata so you can build the application on top.

| 🔌 Connect | 🌐 Host | 📡 Exchange | 🛠️ Integrate |
|---|---|---|---|
| TCP · UDP · reliable UDP | HTTP · WebSocket · multiple protocols | Typed messages · broadcasts · peer routing | TypeScript generation · SFTP · WPF companion |

[Support SocketJack](SPONSORING.md) · Optional GitHub sponsorship, with monthly tiers from $1 to $100.

## 📦 Install

```powershell
dotnet add package SocketJack --version 2026.12.19.2
```

| Package | Target | Purpose |
|---|---|---|
| **[SocketJack](https://www.nuget.org/packages/SocketJack/2026.12.19.2)** | .NET 11, .NET Standard 2.1 | Core networking library · **2026.12.19.2** |
| **[SocketJack.WPF](https://www.nuget.org/packages/SocketJack.WPF/2026.12.19.2)** | Windows / WPF on .NET 11, 10, or 8 | Live control capture and remote input · **2026.12.19.2** |

<details>
<summary><strong>🚀 First connection — typed TCP messages</strong></summary>

Register a callback before connecting. Run the server and client in separate applications, or together while experimenting:

```csharp
using System;
using SocketJack.Net;

// This example deliberately accepts anonymous text, with peer routing disabled.
var options = new NetworkOptions { UsePeerToPeer = false };
options.Authorization.AnonymousMessageTypes.Add(typeof(string));
using var server = new TcpServer(options, 12345);
server.RegisterCallback<string>(e =>
{
    Console.WriteLine(e.Object);
    e.Connection.Send("Received ✓");
});
server.Listen();

using var client = new TcpClient(new NetworkOptions { UsePeerToPeer = false });
client.RegisterCallback<string>(e => Console.WriteLine(e.Object));
if (await client.Connect("127.0.0.1", 12345))
    client.Send("Hello, SocketJack!");
Console.ReadLine();
```

Keep the host application running while connections are in use. Use matching serialization and compression settings on both endpoints.

</details>

## 🆕 What's new in 2026.12.19.2

[Windows worker hosting](https://github.com/hheiroww/SocketJack/blob/master/docs/website-hosting.md) now lets Windows select a window station for the worker and permits .NET to initialize shared runtime objects. Review file permissions before upgrading. The worker's restricting list includes the World SID, so remove Everyone write grants from protected files and their parent directories.

### 2026.12.19.1

[Server-rendered SJX pages](https://github.com/hheiroww/SocketJack/blob/master/docs/sjx-pages.md) use registered handlers and a per-account cache loaded from an encrypted database at startup.

[Modular website hosting](https://github.com/hheiroww/SocketJack/blob/master/docs/website-hosting.md) adds side-by-side workers, release checks, build reports and an embedded administration panel for websites, accounts, tickets and traffic.

### Version control

### Version Control

Use `SocketJack.VersionControl.RevisionControl` to check a saved edit against the latest server revision. Each edit keeps the revision it started from and its own SHA-256 fingerprint.

```csharp
using SocketJack.VersionControl;

bool changed = !RevisionControl.SameContent(baseHash, savedHash);
RevisionState state = RevisionControl.Compare(baseRevision, latestRevision, changed);
```

An **Edited** copy can be submitted with a single-line description from `NormalizeDescription`. A **Behind** copy can sync directly. For **Diverged**, preserve the local edit and let the user compare both versions. Pass a null latest revision when offline. If the local base is ahead of the server, check the source before proceeding.

On the server, authorize the request and call `CanCommit` against the current revision inside the write transaction. Use revision zero when creating a resource. Before advancing a local base, verify the returned content and call `VerifyReceipt` with the resource ID and original revision. Only accept an unchanged receipt when the server confirms a content match.

### Previous releases

SocketJack 2026.12.10 added native .NET 11 builds for Core and WPF. Static directory indexes and ZIP downloads enforce file access rules, and HTTPS reverse proxies validate upstream certificates using platform trust. That release updated the .NET Standard build's System.Text.Json dependency for CVE-2026-128145. Applications on .NET 10 or 11 should use the serviced runtime for their target, starting at 10.0.16 or 11.0.1 respectively. [Microsoft security advisory](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg)

FTP confines each session to its account root, enforces read and write permissions across file operations, and binds data connections to the control peer. Anonymous login requires opt-in. Explicit FTPS protects credentials and file transfers.

The HTTP asset tool can combine explicitly ordered stylesheets into a single fingerprinted file for a shorter first-paint request path. See the [HTTP asset guide](tools/HttpAssets/README.md).

HTTP servers can send resource preload hints with the document response. The asset tools audit staged pages and prepare fingerprinted assets with verified Brotli and gzip variants, conditional requests, and explicit public expiry. See the [HTTP asset guide](tools/HttpAssets/README.md).

`SocketJack.Media.FfmpegSegmentEncoder` encodes supplied BGRA frames as inter-frame H.264 video and supplied PCM as AAC-LC audio. Each independently decodable segment has its own bitrate setting. See the [media segment guide](docs/media-segments.md).

SocketJack 2026.11.14.0 adds a lossless surface tile encoder and browser decoder. Applications can send changed viewport regions first using SB1 byte arrays and independently compressed SBC1 packets. See [Live surface tiles](docs/Binary-network-compression.md#live-surface-tiles).

Hosts can register typed request handlers and fixed HTTPS or WSS connectors. Authored route execution requires a separately configured, operating-system-isolated worker.

`HttpTransferStore.RevokeTarget(owner, target)` invalidates retained upload generations and removes cached payloads, including completed transfers. After an application deletes its canonical file, stale transfer links stop serving bytes and uploading the same content creates a fresh generation. Call revocation before taking application storage locks.

`SocketJack.Security.SocketJackSecurityLoader` provides the public entry point for authenticated private runtimes, with bounded operation requests, account-session callbacks, and asynchronous local module leases. Install the separate signed runtime through heirowInstaller; the public library does not include decryption keys or private service code. See the [SecurityLoader guide](docs/security-loader.md).

This release uses the date code **year.month.day.revision**. It includes the library features below; the install command above selects this exact version.

Download the verified packages and SHA-256 checksums from [GitHub Releases](https://github.com/hheiroww/SocketJack/releases/tag/v2026.12.19.2), or browse both libraries in [GitHub Packages](https://github.com/hheiroww/SocketJack/packages).

`GetOnceAsync` and `SendOnceAsync` return a single response, including redirects, so applications can validate each destination before following it. Existing redirect-following methods keep their behavior.

Version 2026.11.14.1 pairs the SocketJack logo with a networking badge for Core and a window badge for WPF.

| Feature | What changed |
|---|---|
| Adaptive binary compression | Default-on compression for the custom SB1 `BinarySerializer`, with verified reusable encoding plans, dictionary acknowledgements and retained state capped at physical RAM / 16. Set `EnableCompression = false` to disable it. |
| Private connection caches | Set `ShareCompressionDictionary = false` for independent client data. Shared definitions contain exact payload bytes, so use sharing only when every participating peer may receive that data. |
| Protocol compatibility | Wire contracts and optional features are negotiated independently of assembly fingerprints. Unsupported features raise `NetworkOptions.FeatureDisabled`; installations predating negotiation need an endpoint update. |
| HTTP caching | Static disk mappings use content-based ETags and conditional requests. Dynamic routes, templates and streams use `no-store`. |
| Durable data storage | Incremental persistence and recovery checks cover interrupted writes and restart behavior. |

See the [compression guide](docs/Binary-network-compression.md), [measured TCP results](docs/binary-compression-benchmark/2026-10-15-tcp-direct-plans/README.md), and [HTTP caching guide](docs/HTTP-caching.md). Compression can reduce transferred bytes while adding CPU work; the benchmark reports both byte savings and throughput.

## ✨ What's new in 2026.15

This update gives you more control over what a server accepts. You choose which services to open, SQL connections stay on the same machine unless you allow remote access, and approving a local message DLL no longer requires copying its hash by hand.

| Update | What it means for your application |
|---|---|
| 🔀 **Choose your protocols** | A `MutableTcpServer` starts with every protocol disabled. Enable only the services you need, such as HTTP or SocketJack messages. |
| 🗄️ **Control SQL access** | SQL/TDS connections are local-only by default. You can allow your private network or specific remote IP addresses. Database login rules still apply. |
| 🔒 **Easier DLL approval** | Approve your local message assembly and SocketJack calculates its fingerprint. A trusted release hash is still an option when you need stricter control. |
| 📦 **Embedded DLL support** | SafeMode can locate a matching DLL stored as an embedded resource, as well as a normal file on disk. |

**Upgrading an existing server?** Add its required protocols to `EnabledProtocols` before calling `Listen()`. See the [2026.15 setup and upgrade guide](https://github.com/hheiroww/SocketJack/blob/master/docs/UPGRADING-2026.15.md) for examples.

The earlier 2026.14 protections remain: SafeMode is on by default, application messages require authentication unless explicitly allowed anonymously, and administrative actions need separate permission. Reliable UDP, verified file transfers, the custom binary serializer, and SSH.NET 2026.0.0 remain available.

## 🛡️ Authentication and safe type activation

SafeMode is enabled by default. Register message callbacks or add message types to the whitelist; SocketJack automatically registers their assemblies and SHA-256 hashes each reflected DLL location (or matching embedded DLL resource), preserving existing pins. Wire contracts are negotiated independently of DLL hashes: compatible older builds can exchange messages, while unsupported features raise `NetworkOptions.FeatureDisabled`. No server fingerprint is returned. Pre-negotiation installations need a one-time endpoint update; malformed handshakes are rejected.

Authentication is a separate step. A server verifies credentials, then calls `SetAuthenticatedPrincipal` over encrypted TLS. Peer redirects and control messages require explicit authorization callbacks. Administrative DTOs require the `Administrator` role plus an operation policy and cannot be redirected between peers. Remote CLR reflection endpoints reject invocation. Allowlisted constructors, setters, converters, and application handlers remain trusted code.

[Configuration, login flow, limitations and migration](https://github.com/hheiroww/SocketJack/blob/master/docs/SAFEMODE.md)

## 🧭 Feature explorer

<details open>
<summary><strong>📡 Reliable UDP — fragments, acknowledgments, retries & ordering</strong></summary>

`UDP_Reliable` adds a reliable session layer to SocketJack UDP. Ordinary UDP remains the default, and existing applications opt in explicitly.

- **✓ Indexed reassembly:** fragments are placed at their indexed positions; duplicate packets are suppressed.
- **↻ Selective retries:** missing data is retransmitted, with bounded queues and receiver backpressure.
- **⇄ Independent delivery:** the default allows complete messages to proceed independently; callbacks must be thread-safe.
- **≡ Ordered delivery:** set `Ordering = true` when callbacks must follow admission order.
- **📊 Statistics:** inspect wire bytes, retries, queued payload, and smoothed RTT through `ReliableStatistics`.

```csharp
using SocketJack.Net;
using SocketJack.Serialization;

var options = new NetworkOptions
{
    Serializer = new BinarySerializer(),
    UdpReliable = new UdpReliableOptions
    {
        Ordering = false,
        DatagramSize = 1200,
        BufferSize = 32768
    }
};
var client = UDP_Reliable.CreateClient(options);
```

Configure a matching reliable server with its own options instance. `SendAsync` waits for remote transport acceptance, not successful application processing or durable storage; use an explicit application reply for that guarantee.

**Limits:** reliability does not provide encryption. The recorded loopback benchmarks did **not** meet the goal of outperforming TCP on both throughput and latency. Choose this transport for its delivery behavior and measure your own workload.

📖 [API, configuration & limits](https://github.com/hheiroww/SocketJack/blob/master/docs/UDP_Reliable.md)

</details>

<details>
<summary><strong>🧩 Serialization — JSON by default, compact binary when selected</strong></summary>

`System.Text.Json` remains the default. Select `SocketJack.Serialization.BinarySerializer` through `NetworkOptions.Serializer` on both peers to use SocketJack's versioned **SB** wire format.

Binary network compression is enabled by default and learns repeated segments within a bounded memory budget. Use `EnableCompression = false` to disable it. For independent client data, set `ShareCompressionDictionary = false`. See [configuration](docs/Binary-network-compression.md) and the [TCP transfer benchmark](docs/binary-compression-benchmark/2026-10-15-tcp-direct-plans/README.md), including cold starts, partially changing objects and sustained transfers.

| Encoding feature | Behavior |
|---|---|
| Compact integers | Variable-length integer encoding reduces metadata size. |
| Byte arrays | Encoded directly instead of converting payload bytes into JSON text. |
| Uncommon types | JSON fallback retains support beyond the specialized binary cases. |
| Type validation | Decoded wrappers continue through SocketJack's type whitelist checks. |

This is a custom serializer, not `BinaryFormatter`. Register message callbacks or whitelist message types before sending, including nested types where required. Serializer and compression choices must agree between endpoints.


</details>

<details>
<summary><strong>📂 Stream & file transfer — bounded chunks and verified completion</strong></summary>

Reliable UDP sends large files and streams in small pieces instead of loading the whole file into memory. It tracks each piece, verifies the completed file with SHA-256, and lets the receiver decide whether to accept it.

The per-I/O buffer cap is **32 KiB**, not a total-file size limit. Whole-object messages still have separate memory budgets. Configure delivery timeouts and destination handling for your workload; transport acceptance alone does not establish successful storage.

📖 [Transfer APIs and receiver requirements](https://github.com/hheiroww/SocketJack/blob/master/docs/UDP_Reliable.md)

</details>

<details>
<summary><strong>🔐 SSH.NET 2026.0.0 — SFTP client integration</strong></summary>

SocketJack now references **SSH.NET 2026.0.0**. `SocketJack.Net.SftpClient` wraps SSH.NET for remote file operations:

- **🔑 Authentication:** password and private-key options, including encrypted-key passphrases.
- **📁 Directory operations:** list, create, change, rename, and delete.
- **⇅ File operations:** upload/download with progress callbacks; open read/write streams.
- **⚙️ Metadata:** inspect and update SFTP file attributes.
- **⏱️ Configuration:** host, port, username, and connection timeout through `SftpClientOptions`.

The convenience async methods wrap synchronous work with `Task.Run`; they are not a separate native asynchronous transport. SFTP **server** hosting requires an `ISftpServerBackend` implementation; SocketJack does not bundle an SSH server.

📖 [SFTP implementation](https://github.com/hheiroww/SocketJack/blob/master/SocketJack/Net/FtpSftp.cs) · 📦 [SSH.NET package](https://www.nuget.org/packages/SSH.NET/2026.0.0)

</details>

<details>
<summary><strong>🟦 TypeScript — generate clients from mapped HTTP routes</strong></summary>

`HttpServer.GenerateTypeScriptClient()` emits a dependency-free TypeScript client from the server's currently mapped routes. Typed request bodies become TypeScript aliases, path variables become required inputs, and resolvable whitelisted message classes can be emitted as interfaces for WebSocket use.

For a browser application that needs user records and binary media on the same WebSocket, mount an opt-in `ApplicationWebSocket`. The host supplies the account validator or its existing verified session, the exact browser origin, and a private storage directory for each application. Register typed operations and collections, then serve the generated module, declarations, and manifest alongside the frontend. The [browser demo](WebSocketTestApplication/Program.cs) shows the host integration and is intended for loopback testing.

The application client resumes a live session in memory after reconnect and leaves ambiguous mutations for the caller to reconcile. Media can resume at its acknowledged offset. Configure REST and WebSocket connectors on the server with fixed endpoints and explicit per-user authorization. Site route revisions may bind a registered operation, or call a separately provisioned script worker through `IApplicationScriptWorker`.

Use `LanServiceDiscovery.Advertise` and `BrowseAsync` to discover local endpoints, then establish a regular SocketJack connection. Enable `UdpReliable.EnableChannels` at both endpoints to send typed ordered, unordered, or latest-value messages through `SendChannelAsync` and `SendToChannelAsync`. Ordered messages share the session's ordered lane. Latest-value delivery drops older arrivals for that channel. Existing sends use the original lane.

```csharp
using System.IO;
using SocketJack.Net;

var server = new HttpServer(port: 8080);
server.Map("GET", "/health", (connection, request, ct) => new { status = "ok" });

File.WriteAllText("SocketJackClient.ts", server.GenerateTypeScriptClient(
    new TypeScriptClientOptions
    {
        ClassName = "ApiClient",
        BaseUrl = "http://localhost:8080",
        IncludeWebSocketTypes = true
    }));
```

Generate after registering routes. Review generated contracts whenever the server API changes.

</details>

<details>
<summary><strong>🔌 TCP & ordinary UDP — typed callbacks, replies and broadcasts</strong></summary>

`TcpClient` / `TcpServer` provide framed object messaging over TCP. `UdpClient` / `UdpServer` provide the typed callback model for datagrams. Use `RegisterCallback<T>()` to receive a message, reply through its connection, or broadcast through the server.

TCP suits ordered streams and general application traffic. Ordinary UDP suits discovery and lightweight updates where applications tolerate loss. Select reliable UDP explicitly when you need its session delivery semantics.

**Smoothing remote positions in source builds**

Use one `SocketJack.Net.PositionSmoother2D` per remote pointer. Record packet arrivals and sample each display frame with the same local monotonic clock.

```csharp
var path = new SocketJack.Net.PositionSmoother2D(snapDistance: 250);
var clock = System.Diagnostics.Stopwatch.StartNew();

void Received(long sequence, double x, double y) =>
    path.Observe(sequence, clock.Elapsed.TotalMilliseconds, x, y);

bool Frame(out double x, out double y) =>
    path.TrySample(clock.Elapsed.TotalMilliseconds, out x, out y);
```

The default settings interpolate 50 ms behind arrivals, predict up to 50 ms ahead of the last packet and halve the remaining visual error every 24 ms. After a pause, the pointer settles at the last reported position. Set the snap distance in the same units as the coordinates. Reset the path on reconnect or when switching coordinate spaces. Use the original packet coordinates for input actions.

</details>

<details>
<summary><strong>🌐 HTTP & WebSockets — APIs, static files and realtime clients</strong></summary>

`HttpServer` maps methods and paths to handlers, supports typed request bodies, and serves files, directories, redirects, uploads, and streaming responses. WebSocket clients and servers connect browser applications and native peers to typed callbacks and peer metadata.

Static disk mappings use content-based ETags and conditional browser caching; file edits invalidate cached bytes. Dynamic routes, templates, generated responses and streams use `no-store`. See [HTTP caching](docs/HTTP-caching.md).

```csharp
var server = new SocketJack.Net.HttpServer(port: 8080);
server.Map("GET", "/health", (connection, request, ct) => new { status = "ok" });
server.MapDirectory("/static", @"C:\wwwroot");
server.Listen();
```

</details>

<details>
<summary><strong>🔀 Protocol multiplexing — multiple protocols on one listener</strong></summary>

`MutableTcpServer` lets several services share one port and sends each connection to the right handler. The repository includes HTTP, WebSocket, native SocketJack, RTMP, SQL/TDS, and FTP surfaces, with custom protocol handlers for extensions.

Every protocol is disabled by default. Add only the required names to the server's `EnabledProtocols` whitelist before listening:

```csharp
var server = new MutableTcpServer(8080);
server.EnabledProtocols.Add(MutableTcpProtocols.Http);
server.EnabledProtocols.Add(MutableTcpProtocols.WebSocket);
server.Listen();
```

SQL/TDS additionally defaults to loopback-only access. Use `server.SqlOptions.RemoteAccess` to explicitly allow private-network or public clients, or add individual addresses to `AllowedRemoteIpAddresses`. SFTP runs over SSH and needs the separate backend described above; it is not supplied by ordinary TCP protocol detection.

</details>

<details>
<summary><strong>🤝 Peer routing & metadata — discovery and coordinated delivery</strong></summary>

Associate identity and metadata with peers, update that metadata during a connection, and route messages through a coordinating server. This supports room lists, capability registries, service discovery, and peer-directed application traffic. Server-mediated redirects are distinct from a direct peer connection.

</details>

<details>
<summary><strong>🗄️ Data & streaming — SQL surfaces, management routes and RTMP</strong></summary>

The repository includes data-server primitives, SQL/TDS handling, HTTP management routes, and RTMP ingest/relay support. These components can support embedded administration, application records, and media workflows alongside native SocketJack messaging.

See the examples and component source for configuration and supported protocol behavior.

</details>

<details>
<summary><strong>🖥️ WPF companion — live controls and remote input</strong></summary>

The separately versioned `SocketJack.WPF` package shares `FrameworkElement` content as a live image stream and forwards mouse, wheel, text, and keyboard input.

```csharp
using SocketJack.WPF;

IDisposable shareHandle = GameCanvas.Share(client, remotePeer, fps: 10);
IDisposable viewerHandle = client.ViewShare(SharedImage, sharerPeer);
```

This fragment assumes an existing WPF application, connection, and peer references. Dispose the handles to stop sharing/viewing. The current core publishing workflow does not republish the WPF companion.

</details>

<details>
<summary><strong>✅ Publishing & dependency checks — short-lived credentials</strong></summary>

Release builds are checked on Linux and Windows before the package is published.

Before packaging, restore audits direct and transitive dependencies. Known vulnerability warnings and audit-feed failures block the core release. Package audits report known advisories at the time of the check; they do not prove the absence of all security defects.

</details>

## 🛠️ Build and validate from source

Use the .NET 11 SDK, with the .NET 8 runtime installed for compatibility tests. From the repository root:

```powershell
dotnet build SocketJack/SocketJack.csproj -c Release -p:BuildPackage=false
dotnet test SocketJack.Tests/SocketJack.Tests.csproj -c Release -p:BuildPackage=false
dotnet test SocketJack.UdpReliable.Tests/SocketJack.UdpReliable.Tests.csproj -c Release -p:BuildPackage=false --filter "TestCategory!=LargeFile"
```

The core targets .NET 11 and .NET Standard 2.1. The WPF companion and WPF examples require Windows.

## 📚 Documentation

| Resource | What you'll find |
|---|---|
| 📘 [Examples](https://github.com/hheiroww/SocketJack/blob/master/examples.md) | Longer transport and utility examples. |
| 📡 [Reliable UDP guide](https://github.com/hheiroww/SocketJack/blob/master/docs/UDP_Reliable.md) | Options, transfer APIs, limits, and acceptance semantics. |
| 📊 [Reliable UDP benchmark results](https://github.com/hheiroww/SocketJack/blob/master/docs/UDP_Reliable-results.md) | TCP comparison, confidence intervals, acceptance limits, and raw measurements. |
| 🧩 [Binary serializer benchmark results](https://github.com/hheiroww/SocketJack/blob/master/docs/encoder-testing/README.md) | Custom SB encoding/decoding, JSON comparison, allocations, wrapping, and reproduction commands. |
| 🆕 [2026.15 upgrade guide](https://github.com/hheiroww/SocketJack/blob/master/docs/UPGRADING-2026.15.md) | Enable services, choose SQL access, and approve message DLLs. |
| 🗜️ [Binary network compression](docs/Binary-network-compression.md) | Negotiation, private caches, memory limits, and browser consent. |
| 📈 [TCP compression measurements](docs/binary-compression-benchmark/2026-10-15-tcp-direct-plans/README.md) | Cold starts, changing objects, sustained transfers, complete socket bytes, and CPU tradeoffs. |
| 🌐 [HTTP caching](docs/HTTP-caching.md) | Static ETags, conditional requests, and dynamic response policy. |
| 🧪 [GitHub Actions](https://github.com/hheiroww/SocketJack/actions) | Build and publishing results. |
| 📦 [NuGet](https://www.nuget.org/packages/SocketJack) | Published versions and dependencies. |

<details>
<summary><strong>🗺️ Repository map</strong></summary>

| Directory | Role |
|---|---|
| `SocketJack/` | Core networking and package README. |
| `SocketJack.Tests/` | Protocol and HTTP integration tests. |
| `SocketJack.UdpReliable.Tests/` | Reliable UDP correctness and impairment tests. |
| `SocketJack.Windows/` | WPF companion. |
| `SocketJack.WpfBasicGame/` | WPF example application. |
| `docs/` | Protocol guides, benchmarks, and release notes. |

</details>

---

**⚖️ License:** [MIT](https://github.com/hheiroww/SocketJack/blob/master/LICENSE)
