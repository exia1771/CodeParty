using System.Windows.Controls;
using System.Windows.Input;

namespace HarnessHub.Client.Views.Shell;

public partial class FriendsDialog : UserControl
{
    public FriendsDialog()
    {
        InitializeComponent();
    }

    /// <summary>Focus goes to the first control in the body (a card's 加为好友, else 生成凭证's name box…).</summary>
    public void FocusFirst() => Body.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
}
