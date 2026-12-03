using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;

namespace DevAICleaner.Desktop.Cleanup;

internal sealed partial class CleanupConfirmationDialog : Window
{
    internal CleanupConfirmationDialog(CleanupReviewBinding binding)
    {
        binding.VerifyAccess();
        InitializeComponent();
        DataContext = binding;
        var review = binding.Review;
        Title = review.ActionText;
        ActionButton.Content = review.ActionText;
        AutomationProperties.SetName(ActionButton, review.ActionText);
        Summary.Text = review.Summary;
        Scope.ItemsSource = review.EffectiveRoots;
        Warning.Text = review.Warning;
        Warning.Visibility = review.Warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Paths.ItemsSource = review.Entries;
        Paths.SelectedIndex = 0;
        FocusManager.SetFocusedElement(this, CancelButton);
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
    }
}
