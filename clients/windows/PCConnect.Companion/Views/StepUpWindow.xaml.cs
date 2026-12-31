using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PCConnect.Companion.ViewModels;

namespace PCConnect.Companion.Views;

/// <summary>
/// The confirmation a target PC's password policy requires (ADR-0011).
///
/// The wording names the actual consequence — "Shut down Study PC?" — rather
/// than asking the user to confirm an abstraction. A dialog that says "Are you
/// sure?" teaches people to click yes.
/// </summary>
public partial class StepUpWindow : Window
{
    private bool _isClosing;

    public StepUpWindow(string commandType, string deviceName, string deviceStatus, string? initialError = null)
    {
        if (Application.Current is null)
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PCConnect.Companion;component/Resources/Theme.xaml", UriKind.Absolute),
            });
        }

        InitializeComponent();

        var verb = ShellViewModel.Describe(commandType);

        PromptText.Text = $"{verb} {deviceName}?";
        DeviceStatusText.Text = deviceStatus;
        ConfirmButton.Content = $"{verb} {deviceName}";

        if (TryFindResource(ShellViewModel.IconFor(commandType)) is Geometry glyph)
        {
            CommandIcon.Data = glyph;
        }

        if (!string.IsNullOrWhiteSpace(initialError))
        {
            ErrorText.Text = initialError;
            ErrorText.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => PasswordBox.Focus();
    }

    public string? EnteredPassword { get; private set; }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        if (PasswordBox.Password.Length == 0)
        {
            ErrorText.Text = "Type your PCConnect password.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        EnteredPassword = PasswordBox.Password;
        AnimateAndClose(true);
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        AnimateAndClose(false);
    }

    private void AnimateAndClose(bool result)
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        ConfirmButton.IsEnabled = false;
        PasswordBox.IsEnabled = false;

        if (Content is FrameworkElement root)
        {
            var scale = new ScaleTransform(1.0, 1.0);
            root.RenderTransformOrigin = new Point(0.5, 0.5);
            root.RenderTransform = scale;

            var anim = new System.Windows.Media.Animation.DoubleAnimation(0.90, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
            };
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
            };
            fade.Completed += (_, _) => SetDialogResultSafely(result);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            root.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            SetDialogResultSafely(result);
        }
    }

    private void SetDialogResultSafely(bool result)
    {
        if (!IsLoaded)
        {
            return;
        }

        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // Window was already closed or is not currently modal.
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnConfirm(sender, e);
        }
    }
}
