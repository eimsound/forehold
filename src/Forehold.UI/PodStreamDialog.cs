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

    sealed class PodStreamDialog(ContentDialog dialog, CancellationToken token) : ModalDialog
    {
        readonly TaskCompletionSource<ContentDialogResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration revoked;
        internal Task<ContentDialogResult> Result => completion.Task;
        ContentDialogResult result = ContentDialogResult.None;

        protected override void OnRelease()
        {
            revoked.Unregister();
            completion.TrySetResult(result);
        }

        protected override Node Build()
        {
            var window = AppWindow.Of(this);
            void Close() => CloseOverlay();
            bool Ready() => !token.IsCancellationRequested && dialog.IsPrimaryButtonEnabled?.Invoke() == true;
            void Accept()
            {
                if (!Ready()) return;
                result = ContentDialogResult.Primary;
                Close();
            }
            revoked = token.Register(() => window.Post(() => WindowHost?.RemoveOverlay(this)));
            var cancel = Button(dialog.CloseButtonText!, Close).Grow();
            window.Post(() => { if (cancel.IsMounted) cancel.Focus(); });
            return DialogSurface(Column(
                ScrollView(Column(Text(dialog.Title!).FontSize(20).FontWeight(600).MaxLines(2),
                        dialog.Content!()).Padding(24).Gap(12).AlignItems(Align.Stretch))
                    .AlignSelf(Align.Stretch).Style(ContentDialogStyles.ContentArea).MaxHeight(() => Math.Max(120, window.Size.Height - 122)),
                HRule(),
                Row(AccentButton(dialog.PrimaryButtonText!, Accept).Enabled(Ready).Grow(), cancel).Gap(8).Padding(24))
                .Width(() => Math.Min(548, window.Size.Width * .95f)).Style(ContentDialogStyles.Card))
                .AccessibleName(dialog.Title!)
                .Semantics(s => s.Role(SemanticRole.Dialog).Modal()).Shortcut(new(Key.Escape), Close);
        }
    }
}
