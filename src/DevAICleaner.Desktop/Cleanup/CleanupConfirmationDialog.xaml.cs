using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
        Paths.SelectionChanged += OnPathSelectionChanged;
        Paths.ItemsSource = review.Entries;
        Paths.SelectedIndex = 0;
        FocusManager.SetFocusedElement(this, CancelButton);
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
    }

    private void OnPathSelectionChanged(object sender, SelectionChangedEventArgs args) =>
        DisplayOrderedPath((Paths.SelectedItem as CleanupReviewEntry)?.FullPath);

    private void DisplayOrderedPath(string? path)
    {
        var children = OrderedComponents.Children;
        children.Clear();
        if (path is not null)
        {
            // Separate text blocks keep bidirectional layout inside each component.
            // The literal Detail text and the reviewed path remain untouched.
            var components = path.Split('\\');
            for (var index = 0; index < components.Length; index++)
            {
                if (index != 0)
                    children.Add(new TextBlock { Text = "\\", Margin = new Thickness(3, 0, 3, 0) });
                var component = new TextBlock { Text = components[index] };
                if (index == components.Length - 1)
                    component.FontWeight = FontWeights.SemiBold;
                children.Add(component);
            }
        }
        OrderedPath.ScrollToLeftEnd();
    }
}
