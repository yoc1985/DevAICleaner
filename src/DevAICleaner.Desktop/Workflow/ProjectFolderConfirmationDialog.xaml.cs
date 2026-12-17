using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using DevAICleaner.Desktop.Cleanup;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class ProjectFolderConfirmationDialog : Window
{
    internal ProjectFolderConfirmationDialog(ProjectFolderConfirmation confirmation)
    {
        InitializeComponent();
        if (confirmation.Action == CleanupAction.Recycle)
        {
            Title = confirmation.FullPath.Contains('\n')
                ? "Mover ambas carpetas a la Papelera"
                : "Mover la carpeta a la Papelera";
            ConfirmButton.Content = "Mover a la Papelera";
            AutomationProperties.SetAutomationId(ConfirmButton, "ProjectFolderConfirmRecycle");
        }
        else if (confirmation.Action != CleanupAction.PermanentDelete)
            throw new ArgumentOutOfRangeException(nameof(confirmation));
        DataContext = confirmation;
        DisplayOrderedPaths(confirmation.FullPath);
        FocusManager.SetFocusedElement(this, CancelButton);
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
    }

    private void DisplayOrderedPaths(string literal)
    {
        // Isolate each component from its neighbors so adjacent RTL names cannot reorder
        // across a separator. The bound literal field and the confirmation stay unchanged.
        foreach (var target in literal.Split('\n'))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var components = target.Split('\\');
            for (var index = 0; index < components.Length - 1; index++)
            {
                row.Children.Add(new TextBlock { Text = components[index] });
                row.Children.Add(new TextBlock { Text = "\\", Margin = new Thickness(3, 0, 3, 0) });
            }
            row.Children.Add(new TextBlock { Text = components[^1], FontWeight = FontWeights.SemiBold });
            OrderedPaths.Children.Add(row);
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
