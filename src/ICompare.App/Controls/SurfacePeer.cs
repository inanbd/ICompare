using System.Windows;
using System.Windows.Automation.Peers;

namespace ICompare.App.Controls;

/// <summary>Lets screen readers read what is current on a surface that draws everything itself.</summary>
internal sealed class SurfacePeer(FrameworkElement owner, Func<string> describe) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    protected override bool IsKeyboardFocusableCore() => true;

    protected override string GetNameCore() => describe();
}
