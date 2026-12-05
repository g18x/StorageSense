using System.Windows;
using System.Windows.Input;
using StorageSense.Core;

namespace StorageSense.App;

public partial class LockWindow : Window
{
    private readonly bool _createMode;

    public LockWindow(bool createMode, string? caption = null, string? subtitle = null, string? primaryLabel = null)
    {
        _createMode = createMode;
        InitializeComponent();
        Loaded += (_, _) => PasswordInput.Focus();

        if (!string.IsNullOrWhiteSpace(caption)) TitleText.Text = caption;
        if (!string.IsNullOrWhiteSpace(subtitle)) SubtitleText.Text = subtitle;
        if (!string.IsNullOrWhiteSpace(primaryLabel)) PrimaryButton.Content = primaryLabel;

        if (_createMode)
        {
            TitleText.Text = "Create a password";
            SubtitleText.Text = "Set a password for the first launch. You’ll need it every time StorageSense opens.";
            ConfirmLabel.Visibility = Visibility.Visible;
            ConfirmInput.Visibility = Visibility.Visible;
            PrimaryButton.Content = "Set password";
            HintText.Text = "Use at least 6 characters. This password unlocks full access, including protected-file deletion when you explicitly confirm it.";
        }
    }

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        var password = PasswordInput.Password ?? string.Empty;

        if (_createMode)
        {
            var confirm = ConfirmInput.Password ?? string.Empty;
            if (password.Length < 6)
            {
                ShowError("Password must be at least 6 characters.");
                PasswordInput.Focus();
                return;
            }
            if (!string.Equals(password, confirm, StringComparison.Ordinal))
            {
                ShowError("Passwords do not match.");
                ConfirmInput.SelectAll();
                ConfirmInput.Focus();
                return;
            }

            try
            {
                AppState.Current.SetPassword(password);
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            ShowError("Enter your password.");
            PasswordInput.Focus();
            return;
        }

        if (AppState.Current.Unlock(password))
        {
            DialogResult = true;
            Close();
            return;
        }

        ShowError("Wrong password.");
        PasswordInput.SelectAll();
        PasswordInput.Focus();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBorder.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorText.Text = "";
        ErrorBorder.Visibility = Visibility.Collapsed;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
