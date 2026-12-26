using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Rug.UI.Controls;

/// <summary>
/// Hosts the DevTools preview viewport while exposing a real AutomationPeer
/// bounding rectangle to UIA without interfering with pointer capture or drag events.
/// </summary>
public sealed class PreviewSurfaceControl : ContentControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new SurfacePeer(this);

    private sealed class SurfacePeer(PreviewSurfaceControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(PreviewSurfaceControl);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }
}
