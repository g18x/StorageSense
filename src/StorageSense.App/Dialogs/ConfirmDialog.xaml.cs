using System.Windows;
using System.Windows.Input;

namespace StorageSense.App.Dialogs;

public sealed class ConfirmResult
{
    public bool Confirmed { get; init; }
    public bool UseRecycleBin { get; init; }
}

public partial class ConfirmDialog : Window
{
    private bool _confirmed;

    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public static ConfirmResult Ask(
        Window? owner,
        string title,
        string message,
        string confirmText,
        string? detail = null,
        bool danger = true,
        bool showRecycleOption = false,
        bool recycleDefault = true)
    {
        var dialog = new ConfirmDialog
        {
            Owner = owner is { IsVisible: true } ? owner : null
        };
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            dialog.DetailText.Text = detail;
            dialog.DetailCard.Visibility = Visibility.Visible;
        }
        if (showRecycleOption)
        {
            dialog.RecycleOption.Visibility = Visibility.Visible;
            dialog.RecycleOption.IsChecked = recycleDefault;
        }
        if (!danger)
        {
            dialog.ConfirmButton.Style = (Style)dialog.FindResource("Btn.Primary");
            dialog.IconBadge.Background = (System.Windows.Media.Brush)dialog.FindResource("Brush.AccentSoft");
            dialog.IconGlyph.Foreground = (System.Windows.Media.Brush)dialog.FindResource("Brush.Accent");
            dialog.IconGlyph.Text = "\uE946";
        }

        var result = dialog.ShowDialog();
        return new ConfirmResult
        {
            Confirmed = result == true && dialog._confirmed,
            UseRecycleBin = dialog.RecycleOption.IsChecked == true
        };
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        _confirmed = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _confirmed = false;
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _confirmed = false;
            DialogResult = false;
            Close();
        }
    }
}
