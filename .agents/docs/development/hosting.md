# Connections and Hosting on Linux

## Connections

Use `Profile.Create(absoluteLocalPath, context)` for a new stable ID. Keep the same ID when editing. Paths are opaque references and context comparison is ordinal. Supply only nonsecret references. `ProfileStore(file).Load()` returns an empty array for a missing store and throws for malformed data. `Save(profiles)` replaces the entire file by rename. Use a private application directory and serialize editors. The store never opens a target or resolves credentials.

Own one disposable `Session` per independent selection. `Current` starts null. After explicit selection call `Activate(profile, endpoint, identity, fingerprint, readOnly: true)`. The adapter supplies validated endpoint and nonsecret identity and configuration identifiers. The lease exposes Profile, ProfileId, Endpoint, Identity, Fingerprint, ReadOnly, Generation and Lifetime. Pass Lifetime into all work. Call `Reconnect(expectedLease, endpoint, identity, fingerprint)` on reconnect or changed identity or configuration, even for the same profile. Use Activate to change policy. Disconnect with `Invalidate(expectedLease)`. A stale disconnect returns false. Disposal ends the slot.

Cancellation is marked immediately and callbacks run asynchronously. Call `ThrowIfExpired()` after awaits and at consumption. Keep results keyed by generation and serialize publication with selection changes if updating shared state. A token check alone cannot make a later mutation atomic.

## Hosting

Share one `TaskRegistry(historyLimit: 100)` across the application. Use `using var op = registry.Start(lease, frozenTarget)` with a nonsecret immutable description including scope and stable object ID. Keep the operation alive through the entire forward or stream. Pass op.Token to the work. Snapshot() copies active tasks and bounded completed history. Cancel(op.Id) requests cancellation of just that task. Disconnect requests cancellation of all associated tasks. The owner calls op.Complete(outcome) once cleanup finishes. Use Canceled for proven cancellation, Unconfirmed for pending verification, Confirmed for observed success, Rejected for refusal, Partial for mixed results and Unknown for uncertain effects. Disposal without completion records Unknown. No history is persisted.

Use one `SharedReads<TKey,T>` per resource type. Acquire(lease, key, create) shares an IDisposable by lease and immutable key. Include scope and filters in the key. The synchronous factory runs under a lock, so construct a lightweight owner and run I/O asynchronously. Dispose each subscription. Last release or lease expiry disposes the owner, which must stop its work.

Retain `new ActionPlan(lease, payload, validity, TimeProvider.System)` privately in the action owner. Use an immutable string with the exact frozen parameters or a unique reference to owner-held immutable data. Show the target and ExpiresAt before confirmation. Call Confirm(currentLease) only after explicit approval and use the returned payload without rereading mutable selection. Plans require a writable lease, last at most five minutes and permit one redemption. Recheck authorization and object preconditions at execution. Neither plans nor tasks execute remote operations.

## Cluster and CLI lifetimes

[DesktopSlot](../../../src/Forehold.Application/DesktopSlot.cs) creates the [in-process cluster client](clusters.md) with the lease lifetime. Use a separate slot for each independent selection. Disconnect the expected lease or dispose the slot to cancel outstanding operations and release the transport and listeners.

External commands such as SSH, Compose and kubeconfig exec plugins run on the execution host. Pass cancellation through the [transport](transports.md), [project](projects.md) or [credential](platform.md) adapter that owns the command.
