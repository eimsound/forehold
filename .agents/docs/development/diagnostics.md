# Forehold.Diagnostics (D5a)

Reference src/Forehold.Diagnostics/Forehold.Diagnostics.csproj from the application composition layer. Desktop and Web can supply the same immutable facts from authorized runtime or cluster projections. No transport, discovery, persistence or implicit fetch occurs. Keep each user's selection isolated. Serialize access to each mutable history and share only read snapshots.

```csharp
using Forehold.Diagnostics;

var local = new Instance("engine-profile", Guid.NewGuid(), "full-id", "full-id/start-token");
var pod = new Instance("cluster-profile", Guid.NewGuid(), "pod-uid", "container-runtime-id");
var engine = new Evidence(local, null, "stable", ["PATH"], [], []);
var cluster = new Evidence(pod, null, "stable", null, [], []);
var diff = engine.Compare(cluster);
// Equal tags, unknown digest and unknown key difference.

var logs = new Logs([local, pod], capacity: 500, maxCharacters: 4096);
var time = DateTimeOffset.UnixEpoch;
logs.Append(new(local, time, null, Channel.Combined, "ready", null));
logs.Append(new(pod, time, null, Channel.Combined, null, LogGap.Disconnected));
logs.End(pod, replaced: true);
var rows = logs.Read(contains: "ready");

var cpu = new Metrics(local, Metric.CpuPercentOfOneCore, capacity: 60);
cpu.Append(new(local, cpu.Metric, time, TimeSpan.Zero, null, MetricGap.MissingBaseline));
var state = cpu.Status(time, TimeSpan.FromSeconds(30));
```

Use stable profile IDs, session generations and full immutable identities including the execution attempt. Never use display names or guess a missing instance. Start fresh histories on replacement or reconnect to a new generation. Append returns false for unselected or ended log sources, mismatched metric identities or units, and older metric timestamps. Discard late events. End is terminal and preserves the first reason.

Supply canonical digest strings and platform identifiers including variants. Digest equality requires matching kind and known platform. Tags are independent. Per [PRINCIPLES.md](../../PRINCIPLES.md) (`P03`), preserve full raw environment assignments and canonical host mount paths when readable rather than stripping values; explicitly distinguish unread, denied or truncated fields from verified empty values so hidden or missing fields never compare as equal. Supply canonical host identities for mounts and published ports, including the actual remote host for loopback. Different scopes produce separate entries even for identical paths or bindings. Use null for incomplete collections, including unresolved scopes. Empty sets mean verified absence. A null difference leaves both observations available through Left and Right.

Limit selection size upstream. Logs bounds total entries across the fixed selection and UTF-16 code units per line. Append in receipt order after decoding and deduplication without heuristic keyword or length redaction (`P03`). Source clocks may differ. Oversized lines report explicit truncation/gaps without hiding subsequent lines, eviction counts remain per source, and text filtering preserves gap markers. Treat text as inert data.

Use one series per metric and execution. Supply sample end time and window, report missing intervals explicitly and normalize clocks before checking freshness. Gaps take precedence over age. Values expire strictly after maxAge. There is no interpolation or automatic polling.

Run `dotnet test tests/Forehold.Diagnostics.Tests -c Release`.
Use the exact Guid from SessionLease.Generation for every related source. The examples simulate separate leases.
