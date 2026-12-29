using Fuju.Accessibility;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Use the workspace overlay for Pod reviews. Keep the target and the
    // action in one focus scope and dismiss it when the owner goes away.
    Task<ContentDialogResult> ShowPodReview(ContentDialog dialog, CancellationToken token)
    {
        if (!IsActiveWorkspace || token.IsCancellationRequested || WindowHost is not { } host)
            return Task.FromResult(ContentDialogResult.None);
        var modal = new PodStreamDialog(dialog, token);
        host.ShowOverlay(modal, modal: true);
        return modal.Result;
    }

    sealed class PodStreamDialog(ContentDialog dialog, CancellationToken token) : Component
    {
        readonly TaskCompletionSource<ContentDialogResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration revoked;
        internal Task<ContentDialogResult> Result => completion.Task;
        ContentDialogResult result = ContentDialogResult.None;

        protected override void OnUnmount()
        {
            revoked.Unregister();
            completion.TrySetResult(result);
            base.OnUnmount();
        }

        protected override Node Build()
        {
            var window = AppWindow.Of(this);
            void Close() => WindowHost?.RemoveOverlay(this);
            bool Ready() => !token.IsCancellationRequested && dialog.IsPrimaryButtonEnabled?.Invoke() == true;
            void Accept()
            {
                if (!Ready()) return;
                result = ContentDialogResult.Primary;
                Close();
            }
            revoked = token.Register(() => window.Post(Close));
            var cancel = Button(dialog.CloseButtonText!, Close).Grow();
            window.Post(() => { if (cancel.IsMounted) cancel.Focus(); });
            return Column(Column(
                Text(dialog.Title!).FontSize(20).FontWeight(600),
                ScrollView(dialog.Content!()).MaxHeight(() => window.Size.Height * .7f),
                HRule(),
                Row(AccentButton(dialog.PrimaryButtonText!, Accept).Enabled(Ready).Grow(), cancel).Gap(10))
                .Width(() => Math.Min(540, window.Size.Width * .95f))
                .Gap(16).Padding(22).Background(Paper).CornerRadius(9))
                .AlignItems(Align.Center).Justify(Justify.Center).Background(Color.Hex(0x000000).WithAlpha(.4f))
                .FocusScope(contain: true).AccessibleName(dialog.Title!)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), Close);
        }
    }
}
