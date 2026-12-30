using Fuju.Accessibility;
using Fuju.Platform;

namespace Forehold.Desktop;

internal static class ConfirmationCallout
{
    // Place beside the anchor in the tree. The caller owns the review lifetime and
    // must recheck readiness on submit, and invalidate the review on dismissal.
    internal static PopupNode Show(Node anchor, string question, Func<bool> open, Func<bool> ready,
        Func<Task> confirm, Action dismiss, string testId)
    {
        var look = AppTheme.Design.Popups;
        return ShowPopup(open, () =>
        {
            var popup = PopupNode.Current!;
            // Focus the question first so repeating the opening key cannot commit.
            var body = Column(
                Text(question).FontSize(13).FontWeight(600).Focusable().TestId(testId + "-question"),
                AccentButton(Words.Confirm.Trim(), confirm).MinWidth(88).Enabled(ready).TestId(testId))
                .AlignItems(Align.Center).Gap(12).Padding(14).MinWidth(140).Style(FlyoutStyles.Presenter);
            var surface = Column(body, Canvas(ctx => Pointer(ctx, popup)).Height(8))
                .AlignItems(Align.Stretch).AccessibleName(question).Semantics(s => s.Role(SemanticRole.Dialog));
            return look.AnimateFlyout(surface, popup);
        }, new PopupOptions
        {
            Anchor = anchor, Direction = PopupDirection.Above, Align = PopupAlign.Center,
            Adjustments = PopupAdjustments.Slide | PopupAdjustments.Shrink,
            Gap = look.TargetGap, Margin = look.ShadowMargin,
            Opened = host => host.MoveFocus(), Dismissed = dismiss
        });
    }

    static void Pointer(CanvasContext ctx, PopupNode popup)
    {
        // Placement may slide at a screen edge. Overlap the presenter's bottom
        // border and stroke just the two exposed edges with the same theme tokens.
        var anchor = popup.AnchorBounds();
        float x = anchor.X + anchor.Width / 2 - popup.Placement.X;
        var path = ctx.NewPath().MoveTo(x - 9, -1).LineTo(x, 7.5f).LineTo(x + 9, -1);
        ctx.FillPath(path, ctx.Resolve(FlyoutStyles.Background));
        ctx.StrokePath(path, ctx.Resolve(FlyoutStyles.Border), 1);
    }
}
