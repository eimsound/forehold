namespace Forehold.Desktop;

internal sealed partial class Shell
{
    abstract class ReviewDialog : Component
    {
        ContentDialogOperation? operation;
        bool dismissed;

        // Fuju makes the workspace interactive before the outgoing overlay unmounts.
        // Completion can also precede the UI continuation that performs cleanup.
        internal bool IsDismissed => dismissed || operation?.IsCompleted == true;
        protected bool IsOpen => IsMounted && !IsDismissed;

        internal static void Present(string title, Func<ReviewDialog> create)
        {
            ReviewDialog? review = null;
            var operation = Dialog.Show(new ContentDialog
            {
                Title = title,
                Content = () => review = create(),
                CloseButtonText = Words.Close
            });
            if (review == null) return;
            review.operation = operation;
            operation.GetAwaiter().OnCompleted(review.Dismiss);
        }

        void Dismiss()
        {
            if (dismissed) return;
            dismissed = true;
            OnDismiss();
        }

        protected abstract void OnDismiss();

        protected override void OnUnmount()
        {
            Dismiss();
            base.OnUnmount();
        }
    }
}
