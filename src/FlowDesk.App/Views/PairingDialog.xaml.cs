using System.Windows;
using FlowDesk.Network.Transport;

namespace FlowDesk.App.Views;

public partial class PairingDialog : Window
{
    public PairingDialog(PairingApprovalRequest request)
    {
        InitializeComponent();
        DeviceDetailsText.Text =
            $"'{request.PeerDeviceName}' ({request.PeerAddress}) wants to pair and share keyboard, mouse, and clipboard.";
        CodeText.Text = $"{request.VerificationCode[..3]} {request.VerificationCode[3..]}";
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnDeclineClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
