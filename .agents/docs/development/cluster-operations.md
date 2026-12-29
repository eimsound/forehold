# In-process Kubernetes operations

Use the active [cluster session](clusters.md) for all operations on a selection. The [application layer](application.md) ties the session to a lease and tracks long-running work. The Kubernetes API server enforces access for the selected identity.

## Scale and edit

[Scale preview](../../../src/Forehold.Clusters/KubeWrites.cs) reads the scale subresource, checks the selected UID and performs a dry-run PUT. Show the target, revision, previous count, requested count, server result and expiry. An HPA may later change the replica count. Its presence does not block preview.

On `State.Ok` keep `Plan.Token` in the originating session. Pass it once to `ConfirmScaleAsync` within one minute. Scaling to zero requires `confirmZero`. Confirmation rechecks UID and resource version. On conflict refresh and preview again. After an interrupted submission check the object by UID before deciding whether to retry. `Submitted` records acceptance. Observe status and readiness separately.

For YAML use `ReadManifestAsync`, `DryRunManifestAsync` and `SaveManifestAsync` with the selected `ManifestTarget`. The client limits YAML input to 256 KiB of UTF-8. Keep the baseline and revision with the draft. [Workload operations](../../../src/Forehold.Application/ClusterWorkloads.cs) bind preparation, preview and confirmation to the active session.

## Logs and forwarding

[Pod streams](../../../src/Forehold.Clusters/KubeStreams.cs) use the active transport. Verify the Pod UID and container attempt when displaying logs. The snapshot path in [KubeSession](../../../src/Forehold.Clusters/InProcess.cs) requests a tail of 1,000 lines with a 256 KiB byte limit. Keep cancellation tied to the owning view or task.

[ResolveAsync](../../../src/Forehold.Clusters/KubeForwards.cs) returns forwarding choices for the selected source and port. Verify the Pod UID and remote port with the user. Pass the selected choice to `StartForwardAsync`. The default address is `127.0.0.1` and port zero requests an allocated port on the execution host. Display the returned address and port only on success.

Keep the returned token for `MonitorForwardAsync` and `StopForwardAsync`. Removing or replacing the Pod ends the forward. Select a new target explicitly. [PortTunnel](../../../src/Forehold.Clusters/PortTunnel.cs) handles SPDY over WebSocket. The disposable [envtest](envtest.md) control plane has no kubelet, so use dedicated fixtures for streaming and forwarding.
