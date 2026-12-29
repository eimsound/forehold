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
            ScopeName = NamespaceDraft;
            routes[0] = new(null, ScopeName);
            // Only an explicit initial connection opens Pods. No default
            // namespace means the picker opens without issuing a list.
            if (IsActiveWorkspace && Screen == Surface.Workspace) Go(ResourceType.Pods);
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
        Browser = browser;
        NamespaceDraft = ValidScope(suggestion) ? suggestion : "";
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

    Node ClusterPanel(Profile p) => Row(
        Show(() => Options.Navigation, () => Row(Column(Row(Title(Name(p)).Grow().ToolTip(p.Context!),
                Show(() => p.Production, () => Pill(Words.Production)),
                ActionIcon(I.MoreHorizontal20Regular, Words.ManageConnection, () => EditCluster(p)).TestId("manage"))
                .Gap(6).Height(44).Padding(10, 0).AlignItems(Align.Center),
            HRule(), Show(() => Browser != null, ClusterSidebar, () => Spacer()))
            .Width(() => window.Size.Width < 1000 ? 188 : 232).Background(Side), VRule())),
        Show(() => Browser == null, () => ClusterWelcome(p),
            () => Column(Dynamic(ClusterBody), ForwardStrip(), Show(() => Dock, ActivityDock)).Grow())).Grow();

    static Node TrustLine(string label, string value) => Row(Text(label).FontSize(12).Color(Muted).Wrap().Width(114),
        Text(value.Length == 0 ? Words.Unspecified : value).Wrap().Grow().SelectionArea()).Gap(8);

    Node ClusterWelcome(Profile p) => Center(
        Image(ConnectionMarks.Kubernetes).Width(54).Height(54),
        Text(Name(p)).FontSize(22).FontWeight(600).MaxLines(2).ToolTip(Name(p)),
        Caption(p.Context == Name(p) ? "Kubernetes" : $"Kubernetes · {p.Context}").ToolTip(p.Context!),
        Show(() => Error != "", () => Text(() => Error).Wrap().Color(ThemeColors.Critical)),
        Row(Show(() => Connecting, () => Button(Words.CancelConnection, DisconnectActive).TestId("cancel-open"),
                () => AccentButton(Words.Connect, () => OpenCluster(p)).TestId("connect")),
            SubtleButton(Words.ConnectionDetails, ShowSessionDetails).Enabled(() => !Connecting)).Gap(8));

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
