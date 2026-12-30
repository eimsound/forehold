using Forehold.Connections;
using Forehold.Desktop.Cluster;
using KState = Forehold.Clusters.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    ClusterWorkspace? cluster;
    CancellationTokenRegistration revoked;
    [State] internal partial ClusterReview? Review { get; set; }
    [State] internal partial ClusterBrowser? Browser { get; set; }
    void ReleaseCluster()
    {
        if (cluster == null && Browser == null) return;
        revoked.Unregister();
        var old = cluster;
        cluster = null;
        Browser = null;
        Review = null;
        ResetNavigation();
        if (old == null) return;
        var cleanup = old.DisposeAsync().AsTask();
        retiring.Add(cleanup);
        _ = Observe(cleanup);
    }

    bool Live(ClusterBrowser owner)
    {
        if (Browser != owner || !IsMounted) return false;
        try
        {
            owner.Lease.ThrowIfExpired();
            if (!owner.RequiresApproval) return true;
        }
        catch (OperationCanceledException) { }
        Disconnect();
        Error = Words.AuthorizationExpired;
        return false;
    }

    async Task OpenCluster(Profile p)
    {
        if (!IsActiveWorkspace || Connecting || Target != p || Browser != null || cluster != null || Saving) return;
        var owner = cluster = NewWorkspace();
        Connecting = true;
        Error = "";
        try
        {
            if (!SafeText(p.LocalPath) || !SafeText(p.Context!)) throw new InvalidDataException();
            var pinned = await Task.Run(() => owner.ReviewAsync(p));
            if (cluster != owner) return;
            pinned.Lease.ThrowIfExpired();
            if (!SupportedContext(pinned.Context)) throw new NotSupportedException();
            if (pinned.Context.Context != p.Context || pinned.Lease.Profile != p) throw new UnauthorizedAccessException();
            var result = await Task.Run(() => pinned.ApproveAsync());
            if (cluster != owner) return;
            if (result.State != KState.Ok || result.Browser is not { } browser)
            {
                Disconnect();
                Error = result.State == KState.Changed ? Words.ConfigurationChanged : Problem(result.State);
                return;
            }
            browser.Lease.ThrowIfExpired();
            Review = pinned;
            string ns = p.PreferredNamespace ?? pinned.Context.Namespace;
            ActivateBrowser(browser, ns);
            // The workspace may be hidden while the connection finishes.
            OpenRequested = true;
        }
        catch (Exception e)
        {
            if (cluster != owner) return;
            Disconnect();
            Error = e switch
            {
                UnauthorizedAccessException => Words.FingerprintMismatch,
                NotSupportedException => Words.UnsupportedContext,
                _ => Words.ConfigUnverified
            };
        }
        finally { if (cluster == owner) Connecting = false; }
    }

    internal void ActivateBrowser(ClusterBrowser browser, string suggestion)
    {
        browser.Lease.ThrowIfExpired();
        if (!SameConnection(browser.Lease.Profile, Target) || Target?.Target is not KubeconfigTarget || Browser != null)
            throw new InvalidOperationException();
        Error = "";
        Browser = browser;
        ScopeName = ValidScope(suggestion) ? suggestion : "";
        routes[0] = new(null, ScopeName);
        revoked = browser.Lease.Lifetime.Register(() => window.Post(() => Live(browser)));
        BuildSidebar();
    }

    static string StatusName(KState state) => state switch
    {
        KState.Throttled => Words.StateThrottled,
        KState.Unavailable => Words.StateUnavailable,
        KState.Changed => Words.StateChanged,
        KState.Missing => Words.StateMissing,
        KState.Conflict => Words.StateConflict,
        KState.Managed => Words.StateManaged,
        KState.OwnershipUnknown => Words.StateOwnershipUnknown,
        KState.ZeroConfirmationRequired => Words.StateZeroConfirmationRequired,
        KState.PreviewFailed => Words.StatePreviewFailed,
        KState.Uncertain => Words.StateUncertain,
        KState.Submitted => Words.StateSubmitted,
        KState.Interrupted => Words.StateInterrupted,
        KState.Stopped => Words.StateStopped,
        KState.Invalid => Words.StateInvalid,
        KState.VersionMismatch => Words.StateVersionMismatch,
        KState.Expired => Words.StateExpired,
        KState.Unchanged => Words.StateUnchanged,
        _ => Words.Unknown
    };

    static string Problem(KState state) => state switch
    {
        KState.Ok => "",
        KState.Denied => Words.PermissionDenied,
        KState.Unauthorized => Words.AuthenticationFailed,
        KState.Throttled or KState.Unavailable => Words.ServiceUnavailable(StatusName(state)),
        KState.Changed or KState.Missing or KState.Conflict => Words.TargetChanged(StatusName(state)),
        KState.Managed or KState.OwnershipUnknown => Words.OwnershipUnknown(StatusName(state)),
        KState.Limit => Words.ReadLimitExceeded,
        KState.Unsupported => Words.UnsupportedOperation,
        _ => Words.OperationIncomplete(StatusName(state))
    };

    Node ClusterPanel(Profile p)
    {
        Node Content() => Show(() => Browser == null, () => ConnectionState(p),
            () => Column(Dynamic(ClusterBody), ForwardStrip(), Show(() => Dock, ActivityDock)).Grow());
        return Show(() => Options.Navigation, () => ClusterNavigation(p, Content), Content);
    }

    static Node TrustLine(string label, string value) => Row(Text(label).FontSize(12).Color(Muted).Wrap().Width(114),
        Text(value.Length == 0 ? Words.Unspecified : value).Wrap().Grow().SelectionArea()).Gap(8);

    static Node ClusterIdentity(ClusterReview review)
    {
        var c = review.Context;
        return Column(TrustLine(Words.Cluster, c.Cluster), TrustLine(Words.ApiServer, c.Server),
            TrustLine(Words.User, c.User), TrustLine(Words.SuggestedNamespace, c.Namespace),
            TrustLine(Words.CASource, c.EmbeddedCa ? Words.Embedded : Words.SystemTrustStore),
            TrustLine(Words.ConfigSHA256, review.Fingerprint)
            ).Gap(12);
    }

}
