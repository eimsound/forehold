using Fuju.Animation;
using Fuju.Styling;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    // Editors and multi-step reviews need their own layout. Use ContentDialog's
    // two transitions and the window clock for the lifetime of the passive layer.
    internal abstract class ModalDialog : Component, IAnimator
    {
        readonly Signal<bool> closing = new(false);
        protected bool Released { get; private set; }
        TimeSpan openedAt;
        TimeSpan removeAt;

        protected Node DialogSurface(Node card)
        {
            var host = WindowHost!;
            // On rapid reopen the preceding smoke layer must not dim the window twice.
            for (int i = host.OverlayRoots.Length - 1; i >= 0; i--)
                if (host.OverlayRoots[i] is ModalDialog { Released: true } previous)
                    host.RemoveOverlay(previous);
            openedAt = host.Clock.Now;
            return Column(card.Enter(static s => s.Scale(1.05f), FluentMotion.ControlNormal)
                    .Scale(() => closing.Value ? 1.05f : 1)
                    .Transition(StyleProperties.Scale, FluentMotion.ControlFast))
                .AlignItems(Align.Center).Justify(Justify.Center).Style(ContentDialogStyles.SmokeLayer)
                .Enter(static s => s.Opacity(0), FluentMotion.ControlFaster)
                .Opacity(() => closing.Value ? 0 : 1)
                .Transition(StyleProperties.Opacity, FluentMotion.ControlFaster)
                .FocusScope(contain: true);
        }

        // Release ownership before the transition. A fading editor must neither
        // block the next operation nor clear the next editor's state on unmount.
        protected virtual void OnRelease() { }

        void Release()
        {
            if (Released) return;
            Released = true;
            OnRelease();
        }

        protected override void OnUnmount()
        {
            Release();
            base.OnUnmount();
        }

        internal void CloseOverlay()
        {
            if (WindowHost is not { } host || Released) return;
            // Before the first visible frame there is nothing to fade out.
            if (host.Clock.ReducesMotion || host.Clock.Now <= openedAt)
            {
                host.RemoveOverlay(this);
                return;
            }
            Release();
            if (!IsMounted) return;
            host.SetOverlayPassive(this);
            closing.Value = true;
            removeAt = host.Clock.Now + TimeSpan.FromMilliseconds(167);
            host.Clock.Add(this);
        }

        bool IAnimator.Tick(TimeSpan now, bool reduceMotion)
        {
            if (WindowHost is not { } host) return false;
            if (!reduceMotion && now < removeAt) return true;
            host.RemoveOverlay(this);
            return false;
        }
    }
}
