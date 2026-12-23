using System.Windows.Automation.Peers;

namespace ICompare.App.Controls;

/// <summary>Lets screen readers read the current row of a surface.</summary>
internal sealed class RowSurfacePeer(RowSurface owner, Func<string> describe) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    protected override bool IsKeyboardFocusableCore() => true;

    protected override string GetNameCore() => describe();
}
