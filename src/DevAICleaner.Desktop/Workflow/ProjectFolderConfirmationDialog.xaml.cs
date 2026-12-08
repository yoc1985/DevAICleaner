using System.Windows;
using System.Windows.Input;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class ProjectFolderConfirmationDialog : Window
{
    internal ProjectFolderConfirmationDialog(ProjectFolderConfirmation confirmation)
    {
        InitializeComponent();
        DataContext = confirmation;
        FocusManager.SetFocusedElement(this, CancelButton);
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
