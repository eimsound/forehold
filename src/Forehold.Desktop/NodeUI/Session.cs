using Forehold.Application;
using Forehold.Connections;
using Forehold.Nodes;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record NativeBinding(Profile Profile, Access Mode, string Scope = "", string Tool = "")
    {
        internal bool Valid()
        {
            if (!IsNative(Profile) || !LocalReference(Profile.LocalPath) || !SafeText(Profile.Label ?? "")) return false;
            var kind = Driver(Profile);
            return Mode switch
            {
                Access.Cri or Access.Apple => kind == Mode && Scope == "" && Tool == "",
                Access.Containerd => kind == Mode && Tool == "" && (Scope == "" || ScopeValid(Scope)),
                Access.Nerdctl => kind == Access.Containerd && ScopeValid(Scope) && LocalReference(Tool) &&
                    Path.GetFileName(Tool) == "nerdctl" &&
                    Profile.LocalPath.All(c => char.IsAsciiLetterOrDigit(c) || "/._-".Contains(c)),
                _ => false
            };
        }
    }

    sealed class NativeSession(NativeBinding binding, DesktopSlot owner)
    {
        internal readonly NativeBinding Binding = binding;
        internal readonly DesktopSlot Owner = owner;
        NodeSession? node;
        CliSession? cli;
        internal SessionLease? Lease => node?.Lease ?? cli?.Lease;

        internal async Task OpenAsync(Projects.Cli? fixture, CancellationToken token)
        {
            if (!Binding.Valid()) throw new ArgumentException();
            if (Binding.Mode is Access.Cri or Access.Containerd)
                node = await Owner.NodeAsync(Binding.Profile, NodeAuthorization.ReadDiagnostics, token);
            else cli = await Owner.CliAsync(Binding.Profile, fixture, token);
            Check();
        }

        internal void Check()
        {
            if (Lease is not { ReadOnly: true } lease || Owner.Current != lease || lease.Profile != Binding.Profile ||
                lease.Endpoint != Binding.Profile.LocalPath) throw new OperationCanceledException();
            lease.ThrowIfExpired();
        }

        internal async Task<NativeSnapshot> ReadAsync(CancellationToken token)
        {
            Check();
            var ns = Binding.Scope;
            if (Binding.Mode == Access.Cri) return await NativeSnapshot.CriAsync(node!, token);
            if (Binding.Mode == Access.Containerd)
                return ns.Length == 0 ? NativeSnapshot.Names(await node!.NamespacesAsync(token)) :
                    NativeSnapshot.Containerd(await node!.InventoryAsync(ns, token), ns);
            var nerd = Binding.Mode == Access.Nerdctl;
            var result = nerd ? await cli!.NerdctlAsync(Binding.Tool, ns, token) : await cli!.AppleAsync(token);
            return NativeSnapshot.Cli(result, cli.Lease.Generation, nerd);
        }

        internal Task<Read<Nodes.Detail>> DetailAsync(string id, CancellationToken token)
        {
            Check();
            if (Binding.Mode != Access.Cri) throw new InvalidOperationException();
            return node!.ContainerAsync(id, token);
        }
    }

    internal Projects.Cli? NativeCliFixture { get; set; }
    [State] private partial NativeSession? Native { get; set; }
    [State] internal partial NativeSnapshot? NativeData { get; set; }
    [State] private partial bool NativeBusy { get; set; }
    [State] private partial string NativeError { get; set; } = "";
    [State] private partial string SuggestedScope { get; set; } = "";
    CancellationTokenSource? nativeRequest;
    internal SessionLease? NativeLease => Native?.Lease;
    internal bool NativeConnected => NativeData?.Available == true && NativeLease is { Lifetime.IsCancellationRequested: false };

    internal void ReleaseNative()
    {
        var old = Native;
        Native = null;
        NativeData = null;
        NativeError = SuggestedScope = "";
        NativeBusy = false;
        Cancel(ref nativeRequest);
        if (old == null) return;
        var cleanup = Retire(old.Owner);
        retiring.Add(cleanup);
        _ = Observe(cleanup);
    }

    async Task LoadNative(NativeSession session, bool open)
    {
        if (!IsActiveWorkspace || Saving || NativeBusy || !SameConnection(Target, session.Binding.Profile) || Native != session) return;
        using var request = nativeRequest = new();
        NativeBusy = true;
        NativeError = "";
        NativeData = null;
        var fixture = NativeCliFixture;
        try
        {
            var snapshot = await Task.Run(async () =>
            {
                if (open) await session.OpenAsync(fixture, request.Token);
                return await session.ReadAsync(request.Token);
            }, request.Token);
            if (Native != session || nativeRequest != request || !SameConnection(Target, session.Binding.Profile) || !IsMounted) return;
            session.Check();
            NativeData = snapshot;
        }
        catch (Exception e)
        {
            if (Native == session && nativeRequest == request && IsMounted)
            {
                ReleaseNative();
                NativeError = Describe(e);
            }
        }
        finally
        {
            if (nativeRequest == request)
            {
                nativeRequest = null;
                NativeBusy = false;
                UpdateTasks();
            }
        }
    }

    Task AuthorizeNative(NativeBinding binding)
    {
        if (!IsActiveWorkspace || Saving || Screen != Surface.Workspace || Native != null || !SameConnection(Target, binding.Profile) ||
            !Environments.Contains(binding.Profile) || !binding.Valid() || OperatingSystem.IsWindows() ||
            binding.Mode == Access.Apple && !OperatingSystem.IsMacOS() && NativeCliFixture == null)
            return Task.CompletedTask;
        Disconnect();
        Native = new(binding, new(tasks));
        return LoadNative(Native, true);
    }
}
