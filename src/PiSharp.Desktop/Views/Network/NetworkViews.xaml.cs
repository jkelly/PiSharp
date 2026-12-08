// Code-behind for Settings › Network and its pairing / peer dialogs.
using System.Windows.Controls;

namespace PiSharp.Desktop.Views.Network;

public partial class NetworkSettingsView : UserControl
{
    public NetworkSettingsView() => InitializeComponent();
}

public partial class PairHostDialog : UserControl
{
    public PairHostDialog() => InitializeComponent();
}

public partial class AddPeerDialog : UserControl
{
    public AddPeerDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (First.IsEnabled) First.Focus(); };
    }
}
